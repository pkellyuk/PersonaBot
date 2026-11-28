using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using DiscUtils.Iso9660;

namespace PersonaBot;

/// <summary>A clean, headless Linux VM. The failed guest is never booted to inspect or repair it.</summary>
public static class RescueVm
{
    public const string ReadyMarker = "PERSONABOT_RESCUE_READY";
    public const string RepairMarker = "PERSONABOT_RESCUE_REPAIRED";

    public static bool Supports(Machine machine) => !machine.IsOriginal
        && machine.Distribution is "ubuntu-24.04" or "debian-13";

    public static string CloudConfig => $$"""
        #cloud-config
        ssh_pwauth: false
        disable_root: true
        package_update: false
        growpart:
          devices: ['/']
        write_files:
          - path: /usr/local/sbin/personabot-rescue-console
            permissions: '0700'
            content: |
              #!/bin/sh
              stty sane -echo
              export PS1='' TERM=dumb
              echo {{ReadyMarker}} > /dev/ttyS0
              exec /bin/sh -i
          - path: /etc/systemd/system/serial-getty@hvc0.service.d/personabot.conf
            permissions: '0644'
            content: |
              [Service]
              ExecStart=
              ExecStart=-/sbin/agetty --autologin root --login-program /usr/local/sbin/personabot-rescue-console --noclear %I 115200 dumb
        runcmd:
          - [systemctl, daemon-reload]
          - [systemctl, restart, serial-getty@hvc0.service]
        """.Replace("\r\n", "\n") + "\n";

    /// <summary>Read-only inspection uses noload: even ext4 journal replay cannot write to the source.</summary>
    public static string InspectionScript(bool repair) => $$"""
        set -u
        export LC_ALL=C
        echo 'PersonaBot independent rescue environment'
        lsblk -o NAME,SIZE,FSTYPE,LABEL /dev/vdb
        mkdir -p /mnt/personabot
        root=''
        # Hotplug's udev filesystem cache can lag behind the block device. Probe the actual
        # partition superblocks instead of treating an empty lsblk FSTYPE as a broken disk.
        for attempt in $(seq 1 20); do
            for part in $(lsblk -lnpo NAME /dev/vdb); do
                case "$part" in /dev/vdb|/dev/vdb[0-9]*) ;; *) continue ;; esac
                [ "$(blkid -p -s TYPE -o value "$part" 2>/dev/null)" = ext4 ] || continue
                if mount -t ext4 -o ro,noload "$part" /mnt/personabot; then
                    if [ -f /mnt/personabot/etc/os-release ]; then root=$part; umount /mnt/personabot; break; fi
                    umount /mnt/personabot
                fi
            done
            [ -n "$root" ] && break
            sleep 0.5
        done
        if [ -z "$root" ]; then
            echo 'No readable ext4 Linux root was found. Encrypted, LVM and badly damaged filesystems need manual recovery.'
            false
        else
            echo "Root filesystem: $root"
            {{(repair ? "e2fsck -p \"$root\"" : "e2fsck -fn \"$root\"")}}
            checked=$?
            echo "Filesystem check exit code: $checked"
            if mount -t ext4 -o ro,noload "$root" /mnt/personabot; then
                echo '--- Free disk space ---'
                df -h /mnt/personabot
                echo '--- Installed operating system ---'
                cat /mnt/personabot/etc/os-release
                echo '--- Filesystem mounts ---'
                cat /mnt/personabot/etc/fstab
                echo '--- Browser package ---'
                dpkg-query --admindir=/mnt/personabot/var/lib/dpkg -W -f='${Package} ${Version}\n' firefox firefox-esr snapd 2>/dev/null || true
                echo '--- Desktop service log (last boot) ---'
                journalctl --directory=/mnt/personabot/var/log/journal -u personabot-desktop.service --no-pager -n 30 2>/dev/null || true
                umount /mnt/personabot
            else
                echo 'The root filesystem could not be mounted. Keep the original disk for manual recovery.'
                checked=8
            fi
            {{(repair ? "if [ \"$checked\" -le 2 ]; then sync; echo " + RepairMarker + "; else false; fi" : "true")}}
        fi
        """;

    public static async Task<RescueResult> RunAsync(Machine machine, Settings settings, bool repair, Action<string> status, CancellationToken token)
    {
        if (!Supports(machine)) throw new NotSupportedException(Loc.Text("Independent rescue currently supports Debian and Ubuntu cloud disks."));
        using var lease = MachineLease.Acquire(machine.Folder);
        RecoveryDiskSwap.RecoverInterrupted(machine.Folder);
        var original = Path.GetFullPath(Path.Combine(machine.Folder, CloudInstaller.DiskName));
        // Also reject a QEMU started outside PersonaBot's lease mechanism.
        using (File.Open(original, FileMode.Open, FileAccess.Read, FileShare.None)) { }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(10));
        var ct = limit.Token;
        status(Loc.Text("Checking the original disk before rescue…"));
        var fingerprint = await FingerprintAsync(original, ct);
        var folder = Path.Combine(machine.Folder, "recovery", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var reportPath = Path.Combine(folder, "report.txt");
        await File.WriteAllTextAsync(reportPath, "Rescue started. The original disk is unchanged.\n", ct);
        var qemuImg = Path.Combine(Path.GetDirectoryName(settings.QemuPath)!, "qemu-img.exe");
        var image = await PrepareImageAsync(settings, status, ct);
        var systemDisk = Path.Combine(folder, "rescue.qcow2");
        await VmImage.RunAsync(qemuImg, folder, ct, "create", "-f", "qcow2", "-F", "qcow2", "-b", image, systemDisk, "8G");
        var target = original;
        if (repair)
        {
            target = Path.Combine(folder, "repaired.qcow2");
            await VmImage.RunAsync(qemuImg, folder, ct, "create", "-f", "qcow2", "-F", "qcow2", "-b", original, target);
        }
        WriteSeed(folder);
        var shellPort = FreePort();
        var qmpPort = FreePort();
        while (qmpPort == shellPort) qmpPort = FreePort();
        var bootLog = Path.Combine(folder, "guest-boot.log");
        var info = new ProcessStartInfo(settings.QemuPath)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var argument in BuildArguments(systemDisk, target, shellPort, repair, QemuAcceleration.Choose("x86_64", MachineCatalog.HostArchitecture, WindowsHypervisor.IsAvailable, settings.UseHypervisor), qmpPort))
            info.ArgumentList.Add(argument);
        status(Loc.Text("Starting the independent rescue VM (up to 2 minutes)…"));
        using var process = Process.Start(info) ?? throw new IOException(Loc.Text("The rescue VM could not start."));
        var errors = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        await using var shell = new GuestShell();
        await using var qmp = new QmpClient();
        try
        {
            using var boot = CancellationTokenSource.CreateLinkedTokenSource(ct);
            boot.CancelAfter(TimeSpan.FromMinutes(2));
            while (true)
            {
                if (process.HasExited) throw new IOException(Loc.Format("Rescue VM stopped: {0}", await errors));
                if (File.Exists(bootLog) && ReadShared(bootLog).Contains(ReadyMarker, StringComparison.Ordinal)) break;
                await Task.Delay(500, boot.Token);
            }
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(TimeSpan.FromSeconds(15));
            await shell.ConnectAsync(shellPort, connect.Token);
            // Never expose the failed disk to the rescue bootloader. Cloud images cloned from the
            // same source have identical partition UUIDs and Linux could otherwise boot that disk.
            await qmp.ConnectAsync(qmpPort, connect.Token);
            await qmp.ExecuteAsync("device_add", new { driver = "virtio-blk-pci", drive = "target", id = "rescue-target", bus = "rescue-port" }, connect.Token);
            await shell.ExecuteAsync("udevadm settle --timeout=10; test -b /dev/vdb", ct);
            status(repair ? Loc.Text("Repairing the filesystem on a separate disk copy…") : Loc.Text("Inspecting the original disk in read-only mode…"));
            var output = await shell.ExecuteAsync(InspectionScript(repair), ct);
            await File.WriteAllTextAsync(reportPath, output, ct);
            var repaired = repair && output.Split('\n').Any(line => line.Trim() == RepairMarker)
                && output.TrimEnd().EndsWith("Exit code: 0", StringComparison.Ordinal);
            return new RescueResult(repaired ? Loc.Text("Filesystem repair completed on a separate copy. Review the report before using it.")
                : repair ? Loc.Text("The filesystem needs further recovery. The original disk is unchanged; review the rescue report.")
                : Loc.Text("Rescue inspection finished. The original disk is unchanged; review the report for the cause."), reportPath, repaired ? target : null, fingerprint);
        }
        catch (Exception ex)
        {
            await File.AppendAllTextAsync(reportPath, "\nRescue did not complete: " + ex.Message + "\nBoot log: " + bootLog, CancellationToken.None);
            throw;
        }
        finally
        {
            // The source is read-only or a backing file; stopping rescue never writes to it.
            if (!process.HasExited)
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                try { await shell.ExecuteAsync("sync; systemctl poweroff --no-block", stop.Token); await process.WaitForExitAsync(stop.Token); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or NullReferenceException)
                { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            }
            await process.WaitForExitAsync();
            await File.WriteAllTextAsync(Path.Combine(folder, "qemu.log"), await errors + await stdout);
        }
    }

    internal static IReadOnlyList<string> BuildArguments(string systemDisk, string target, int shellPort, bool repair, string accelerator, int qmpPort = 12346)
    {
        if (shellPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(shellPort));
        static string Disk(string path) => Path.GetFullPath(path).Replace(",", ",,", StringComparison.Ordinal);
        return ["-name", "PersonaBot Rescue", "-nodefaults", "-machine", "q35", "-accel", accelerator,
            "-smp", "2", "-m", "1024", "-display", "none", "-monitor", "none", "-no-reboot",
            "-device", "pcie-root-port,id=rescue-port,chassis=1,slot=1",
            "-drive", $"file={Disk(systemDisk)},format=qcow2,if=virtio,index=0",
            "-drive", $"file={Disk(target)},format=qcow2,if=none,id=target" + (repair ? "" : ",readonly=on"),
            "-device", "virtio-scsi-pci,id=seed-controller",
            "-drive", "file=seed.iso,format=raw,if=none,id=seed,media=cdrom,readonly=on",
            "-device", "scsi-cd,drive=seed,bus=seed-controller.0",
            "-qmp", $"tcp:127.0.0.1:{qmpPort},server=on,wait=off",
            // DHCP lets the stock cloud image complete network-online, but restrict=on blocks
            // all guest access to the host, internet and other guests. No ports are forwarded.
            "-nic", "user,model=virtio-net-pci,restrict=on", "-device", "virtio-rng-pci", "-serial", "file:guest-boot.log",
            "-device", "virtio-serial-pci", "-chardev", $"socket,id=shell,host=127.0.0.1,port={shellPort},server=on,wait=off",
            "-device", "virtconsole,chardev=shell"];
    }

    internal static async Task<string> PrepareImageAsync(Settings settings, Action<string> status, CancellationToken token)
    {
        // A minimal independent OS, with no desktop provisioning or package downloads.
        var image = CloudImages.All.Single(i => i.Distribution == "debian-13" && i.Architecture == "x86_64");
        var cache = Path.Combine(Settings.Root, "RescueImages");
        Directory.CreateDirectory(cache);
        using var cacheLease = MachineLease.Acquire(cache);
        var path = Path.Combine(cache, image.FileName);
        var hashPath = path + ".sha512";
        if (File.Exists(path) && File.Exists(hashPath)
            && await CloudInstaller.MatchesAsync(path, (await File.ReadAllTextAsync(hashPath, token)).Trim(), image.Hash, token)) return path;
        status(Loc.Text("Downloading the rescue environment. It is cached for future recoveries…"));
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        var checksum = CloudImages.ReadChecksum(await client.GetStringAsync(image.BaseUrl + image.ChecksumFile, token), image.FileName);
        await CloudInstaller.DownloadAsync(client, image.BaseUrl + image.FileName, path, Loc.Text("rescue image"), status, token);
        if (!await CloudInstaller.MatchesAsync(path, checksum, image.Hash, token)) throw new IOException(Loc.Text("The rescue image failed its published checksum check."));
        await File.WriteAllTextAsync(hashPath, checksum, token);
        return path;
    }

    private static void WriteSeed(string folder)
    {
        var builder = new CDBuilder { UseJoliet = true, VolumeIdentifier = "cidata" };
        builder.AddFile("meta-data", Encoding.UTF8.GetBytes("instance-id: rescue-" + Guid.NewGuid().ToString("N") + "\nlocal-hostname: personabot-rescue\n"));
        builder.AddFile("user-data", Encoding.UTF8.GetBytes(CloudConfig));
        builder.Build(Path.Combine(folder, "seed.iso"));
    }

    private static int FreePort()
    { using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }

    private static string ReadShared(string path)
    { using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); using var reader = new StreamReader(stream); return reader.ReadToEnd(); }

    internal static async Task<string> FingerprintAsync(string path, CancellationToken token)
    { await using var stream = File.OpenRead(path); return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)); }
}

/// <summary>Flatten before swapping disks; keep the original, and recover a crash between the two renames.</summary>
public static class RecoveryDiskSwap
{
    private const string Journal = "rescue-swap.json";
    private sealed record Swap(string Backup, string Candidate);

    public static void RecoverInterrupted(string folder)
    {
        var journal = Path.Combine(folder, Journal);
        if (!File.Exists(journal)) return;
        var swap = JsonSerializer.Deserialize<Swap>(File.ReadAllText(journal)) ?? throw new IOException("Invalid rescue swap record.");
        string Safe(string name)
        {
            if (Path.GetFileName(name) != name || !name.StartsWith("desktop-rescue-", StringComparison.Ordinal) || !name.EndsWith(".qcow2", StringComparison.Ordinal))
                throw new IOException("Invalid rescue disk name.");
            return Path.Combine(folder, name);
        }
        var backup = Safe(swap.Backup); _ = Safe(swap.Candidate);
        var original = Path.Combine(folder, CloudInstaller.DiskName);
        if (!File.Exists(original))
        {
            if (!File.Exists(backup)) throw new IOException(Loc.Text("The interrupted rescue swap needs manual recovery: both disks are missing."));
            File.Move(backup, original);
        }
        File.Delete(journal);
    }

    public static async Task ApplyAsync(Machine machine, Settings settings, RescueResult result, CancellationToken token)
    {
        using var lease = MachineLease.Acquire(machine.Folder);
        RecoverInterrupted(machine.Folder);
        var recovered = Path.GetFullPath(result.RepairedDisk ?? throw new ArgumentException("No repaired disk was produced."));
        var recoveryFolder = Path.GetFullPath(Path.Combine(machine.Folder, "recovery")) + Path.DirectorySeparatorChar;
        if (!recovered.StartsWith(recoveryFolder, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(recovered) != "repaired.qcow2")
            throw new ArgumentException("The repaired disk is outside this machine's recovery folder.");
        var original = Path.Combine(machine.Folder, CloudInstaller.DiskName);
        using (File.Open(original, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        if (result.SourceFingerprint == null || await RescueVm.FingerprintAsync(original, token) != result.SourceFingerprint)
            throw new IOException(Loc.Text("The original disk has changed since rescue. Run a new rescue before applying a repair."));
        var id = Guid.NewGuid().ToString("N");
        var swap = new Swap($"desktop-rescue-{id}-original.qcow2", $"desktop-rescue-{id}-candidate.qcow2");
        var candidate = Path.Combine(machine.Folder, swap.Candidate);
        var qemuImg = Path.Combine(Path.GetDirectoryName(settings.QemuPath)!, "qemu-img.exe");
        await VmImage.RunAsync(qemuImg, machine.Folder, token, "convert", "-f", "qcow2", "-O", "qcow2", recovered, candidate);
        token.ThrowIfCancellationRequested();
        var journal = Path.Combine(machine.Folder, Journal);
        using (var file = new FileStream(journal, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { var bytes = JsonSerializer.SerializeToUtf8Bytes(swap); file.Write(bytes); file.Flush(flushToDisk: true); }
        try
        {
            File.Move(original, Path.Combine(machine.Folder, swap.Backup));
            File.Move(candidate, original);
            File.Delete(journal);
        }
        catch { RecoverInterrupted(machine.Folder); throw; }
    }
}
