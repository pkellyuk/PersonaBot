using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PersonaBot;

internal static class VmHealthCheck
{
    private static readonly SemaphoreSlim ImagePreparation = new(1);

    internal static async Task<HealthCheckResult> RunAsync(Settings settings, Machine machine, Action<string> status, CancellationToken token)
    {
        var disk = Path.GetFullPath(MachineResources.DiskPath(machine));
        var diskName = Path.GetFileName(disk);
        var qemu = Path.Combine(BundledQemu.DirectoryPath, "qemu-system-x86_64.exe");
        var qemuImg = Path.Combine(BundledQemu.DirectoryPath, "qemu-img.exe");
        var work = Path.Combine(machine.Folder, "HealthChecks", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var report = Path.Combine(work, "health-check.log");
        var overlay = Path.Combine(work, "health-overlay.qcow2");
        var patched = Path.Combine(work, "repaired.qcow2");
        string? backup = null;
        try
        {
            if (!File.Exists(disk)) throw new IOException(Loc.Text("The VM disk is missing."));
            var image = await PrepareImageAsync(status, token);
            status(Loc.Text("Checking the VM disk image…"));
            await VmImage.RunAsync(qemuImg, work, token, "check", "--output=json", disk);
            if (diskName == "userdata.qcow2")
                await VmImage.RunAsync(qemuImg, work, token, "check", "--output=json", Path.Combine(machine.Folder, "desktop.qcow2"));
            await VmImage.RunAsync(qemuImg, work, token, "create", "-f", "qcow2", "-F", "qcow2", "-b", disk, overlay);

            status(Loc.Text("Booting Tiny Core rescue Linux…"));
            string summary;
            bool repaired;
            using (var rescue = StartRescue(qemu, image, work, out var port))
            {
                try
                {
                    await using var shell = new GuestShell();
                    using (var startup = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        startup.CancelAfter(TimeSpan.FromSeconds(60));
                        try { await ConnectAsync(shell, rescue, port, work, startup.Token); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                        {
                            throw new IOException(Loc.Text("The rescue terminal did not respond. See rescue-boot.log."));
                        }
                    }
                    status(Loc.Text("Checking guest filesystems…"));
                    var check = await shell.ExecuteAsync(machine.IsOriginal ? CheckScript + "\n" + TinyCoreDesktopCheck : CheckScript, token);
                    await File.WriteAllTextAsync(report, check, token);
                    if (!Succeeded(check)) throw new IOException(Loc.Text("The rescue filesystem checks could not run."));
                    // Keep filesystem contents, labels and filenames out of the provider request.
                    var checks = check.Split('\n').Select(line => line.TrimEnd())
                        .Where(line => line.StartsWith("PB_EXT_CHECK ", StringComparison.Ordinal)).ToArray();
                    var needsRepair = checks.Any(line => line.EndsWith(" needs-repair", StringComparison.Ordinal));
                    var missingDesktop = machine.IsOriginal && check.Split('\n').Any(line => line.TrimEnd() == "PB_TINYCORE_DESKTOP_MISSING");
                    var evidence = $"Guest: {machine.Distribution}, {machine.Architecture}. Disk: {diskName}.\n{BootIndicators(machine)}\n" +
                        $"Filesystem check exit codes (0 clean, 4 errors left uncorrected):\n{string.Join("\n", checks)}\nExt filesystems found: {checks.Length}";
                    if (missingDesktop) evidence += "\nThe Tiny Core home directory is missing its generated .desktop settings file.";
                    await File.AppendAllTextAsync(report, "\n" + evidence, token);
                    HealthCheckAdvice? advice = null;
                    if (!string.IsNullOrEmpty(settings.ProtectedApiKey) ||
                        Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var providerUri) && providerUri.IsLoopback)
                    {
                        status(Loc.Text("The AI is reviewing the health check…"));
                        try { advice = await HealthCheckAdvice.DiagnoseAsync(settings, evidence, token); }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            Trace.TraceWarning("Health check AI unavailable: " + ex.GetType().Name);
                        }
                    }
                    summary = advice?.Summary ?? (checks.Length > 0
                        ? Loc.Format(needsRepair
                            ? "Checked {0} ext filesystem(s). Filesystem inconsistencies were found. AI diagnosis was unavailable."
                            : "Checked {0} ext filesystem(s). AI diagnosis was unavailable.", checks.Length)
                        : Loc.Text("No ext filesystems were found on this disk. AI diagnosis was unavailable."));
                    repaired = needsRepair && (advice?.RepairFilesystem ?? true);
                    if (repaired)
                    {
                        status(Loc.Text("Repairing the filesystem on a copy…"));
                        var result = await shell.ExecuteAsync(RepairScript, token);
                        await File.AppendAllTextAsync(report, "\n" + result, token);
                        repaired = Succeeded(result);
                        summary += repaired ? Loc.Text("\nFilesystem repair passed verification.") : Loc.Text("\nThe repair did not pass verification. The original disk was kept.");
                    }
                    if ((!needsRepair || repaired) && missingDesktop && (advice?.RestoreTinyCoreDesktop ?? true))
                    {
                        status(Loc.Text("Restoring Tiny Core desktop settings on the copy…"));
                        var result = await shell.ExecuteAsync(TinyCoreDesktopRepair, token);
                        await File.AppendAllTextAsync(report, "\n" + result, token);
                        repaired = Succeeded(result);
                        summary += repaired ? Loc.Text("\nRestored Tiny Core's desktop settings.") : Loc.Text("\nDesktop settings could not be restored. The original disk was kept.");
                    }
                }
                finally
                {
                    if (!rescue.HasExited) rescue.Kill(entireProcessTree: true);
                    await rescue.WaitForExitAsync();
                }
            }
            if (repaired)
            {
                status(Loc.Text("Saving the verified repair and keeping the original disk…"));
                await VmImage.RunAsync(qemuImg, work, token, "convert", "-O", "qcow2", overlay, patched);
                await VmImage.RunAsync(qemuImg, work, token, "check", patched);
                token.ThrowIfCancellationRequested();
                // Keep the original in the VM folder so relative backing paths still resolve.
                backup = Path.Combine(machine.Folder, $"health-backup-{Path.GetFileName(work)}-{diskName}");
                File.Replace(patched, disk, backup);
            }
            await File.AppendAllTextAsync(report, "\n" + summary + (backup == null ? "" : "\nOriginal disk: " + backup), CancellationToken.None);
            return new HealthCheckResult(summary, report, backup);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            await File.AppendAllTextAsync(report, "\nHealth check failed: " + ex.Message, CancellationToken.None);
            return new HealthCheckResult(Loc.Format("Health check failed: {0}", ex.Message), report, backup);
        }
        finally
        {
            TryDelete(overlay);
            TryDelete(patched);
        }
    }

    private static bool Succeeded(string result) => result.TrimEnd().EndsWith("\nExit code: 0", StringComparison.Ordinal);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException ex) { Trace.TraceWarning("Rescue cleanup: " + ex.Message); }
        catch (UnauthorizedAccessException ex) { Trace.TraceWarning("Rescue cleanup: " + ex.Message); }
    }

    private static string BootIndicators(Machine machine)
    {
        var signals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Kernel panic"] = "Linux kernel panic",
            ["InitFatalReboot"] = "Android could not mount its boot image",
            ["no surface"] = "Display surface unavailable",
            ["WHPX"] = "Windows hypervisor mentioned in QEMU log",
            ["address already in use"] = "A QEMU port was already in use",
            ["snap applications"] = "Snap application startup failed",
            ["I/O error"] = "I/O error during boot",
            ["EXT4-fs error"] = "Ext4 error during boot"
        };
        var found = new HashSet<string>();
        foreach (var name in new[] { "qemu.log", "guest-boot.log" })
        {
            var path = Path.Combine(machine.Folder, name);
            if (!File.Exists(path)) continue;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(Math.Max(0, stream.Length - 65536), SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            var tail = reader.ReadToEnd();
            foreach (var (marker, meaning) in signals)
                if (tail.Contains(marker, StringComparison.OrdinalIgnoreCase)) found.Add(meaning);
        }
        return found.Count == 0 ? "No recognised boot errors in the recent logs." : string.Join("\n", found);
    }

    private static async Task<string> PrepareImageAsync(Action<string> status, CancellationToken token)
    {
        var root = Path.Combine(Settings.Root, "Rescue", "tinycore-17.1-x86_64");
        await ImagePreparation.WaitAsync(token);
        try
        {
            if (File.Exists(Path.Combine(root, "ready"))) return root;
            Directory.CreateDirectory(root);
            using var lease = MachineLease.Acquire(root);
            var iso = Path.Combine(root, "tinycore.iso");
            await AndroidGuestInstaller.DownloadVerifiedAsync(VmImage.ImageUrl, iso, VmImage.ImageSha256, Loc.Text("Tiny Core rescue image"), status, token);
            await VmImage.RunAsync(Path.Combine(Environment.SystemDirectory, "tar.exe"), root, token, "-xf", iso, "boot/vmlinuz64", "boot/corepure64.gz");
            VmImage.BuildInitrd(Path.Combine(root, "boot", "corepure64.gz"), Path.Combine(root, "rescue.gz"), new Dictionary<string, byte[]>
            {
                ["etc/inittab"] = Encoding.UTF8.GetBytes(VmImage.Inittab),
                ["opt/bootlocal.sh"] = Encoding.UTF8.GetBytes("#!/bin/sh\necho PB_RESCUE_READY > /dev/ttyS0\n")
            });
            await File.WriteAllTextAsync(Path.Combine(root, "ready"), "Tiny Core 17.1", token);
            return root;
        }
        finally { ImagePreparation.Release(); }
    }

    private static Process StartRescue(string qemu, string image, string work, out int port)
    {
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        var info = new ProcessStartInfo(qemu) { WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[]
        {
            "-name", "PersonaBot rescue", "-accel", "tcg,thread=multi", "-cpu", "max", "-smp", "1", "-m", "256",
            "-kernel", Path.Combine(image, "boot", "vmlinuz64"), "-initrd", Path.Combine(image, "rescue.gz"),
            "-append", "text base norestore noswap loglevel=3 console=ttyS0",
            "-drive", "file=health-overlay.qcow2,format=qcow2,if=ide", "-nic", "none", "-display", "none",
            "-serial", "file:rescue-boot.log", "-serial", $"tcp:127.0.0.1:{port},server=on,wait=off", "-no-reboot"
        }) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException(Loc.Text("Could not start the rescue VM."));
    }

    private static async Task ConnectAsync(GuestShell shell, Process process, int port, string work, CancellationToken token)
    {
        while (!process.HasExited)
        {
            var log = Path.Combine(work, "rescue-boot.log");
            try
            {
                using var file = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(file);
                if ((await reader.ReadToEndAsync(token)).Contains("PB_RESCUE_READY", StringComparison.Ordinal))
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(4));
                    try { await shell.ConnectAsync(port, attempt.Token); return; }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                }
                await Task.Delay(250, token);
            }
            catch (FileNotFoundException) { await Task.Delay(250, token); }
            catch (SocketException) when (!token.IsCancellationRequested) { await Task.Delay(250, token); }
        }
        throw new IOException(Loc.Text("The rescue VM exited before its terminal was ready. See rescue-boot.log."));
    }

    // Probe partitions using the rescue image's tools. No guest filesystem is mounted or guest program run.
    private const string CheckScript = """
        command -v e2fsck >/dev/null && command -v blkid >/dev/null || exit 1
        fdisk -l /dev/sda
        count=0
        for device in /dev/sda /dev/sda[0-9]*; do
            [ -b "$device" ] || continue
            case "$(blkid "$device" 2>/dev/null)" in
                *'TYPE="ext2"'*|*'TYPE="ext3"'*|*'TYPE="ext4"'*)
                    count=$((count + 1))
                    e2fsck -fn "$device" >/tmp/health-fsck.log 2>&1
                    result=$?
                    tail -n 12 /tmp/health-fsck.log
                    if [ "$result" -eq 4 ] || grep -Fxq 'Fix? no' /tmp/health-fsck.log; then
                        echo "PB_EXT_CHECK $device $result needs-repair"
                        echo "$device" >>/tmp/health-repair-list
                    else
                        echo "PB_EXT_CHECK $device $result"
                    fi
                    ;;
            esac
        done
        echo "Ext filesystems checked: $count"
        """;

    private const string RepairScript = """
        set -e
        test -s /tmp/health-repair-list
        while read -r device; do
            result=0
            e2fsck -pf "$device" || result=$?
            [ "$result" -eq 0 ] || [ "$result" -eq 1 ] || [ "$result" -eq 2 ] || exit 1
            e2fsck -fn "$device" >/tmp/health-verify.log 2>&1 || { cat /tmp/health-verify.log; exit 1; }
            cat /tmp/health-verify.log
            if grep -Fxq 'Fix? no' /tmp/health-verify.log; then exit 1; fi
        done </tmp/health-repair-list
        sync
        """;

    private const string TinyCoreDesktopCheck = """
        mkdir -p /mnt/health
        if mount -t ext4 -o ro,noload /dev/sda1 /mnt/health; then
            home=/mnt/health/home/tc
            if [ -d "$home" ] && [ "$(realpath "$home")" = "$home" ] &&
               [ ! -e "$home/.desktop" ] && [ ! -L "$home/.desktop" ]; then
                echo PB_TINYCORE_DESKTOP_MISSING
            fi
            umount /mnt/health || exit 1
        fi
        """;

    private const string TinyCoreDesktopRepair = """
        set -e
        mount -t ext4 /dev/sda1 /mnt/health
        trap 'umount /mnt/health' EXIT
        home=/mnt/health/home/tc
        test -d "$home"
        test "$(realpath "$home")" = "$home"
        test ! -e "$home/.desktop"
        test ! -L "$home/.desktop"
        (set -C; printf 'DESKTOP=jwm\nICONS=none\n' > "$home/.desktop")
        chown tc:staff "$home/.desktop"
        grep -Fxq DESKTOP=jwm "$home/.desktop"
        sync
        umount /mnt/health
        trap - EXIT
        """;
}
