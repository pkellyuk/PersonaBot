using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace PersonaBot;

public static class VmImage
{
    internal const string ImageUrl = "https://distro.ibiblio.org/tinycorelinux/17.x/x86_64/release/TinyCorePure64-17.1.iso";
    internal const string ImageSha256 = "5efd0a01e7014e4986738ea4e73348e3f5a71848079dbdad1c9b95c1ac3a3114";
    public static async Task PrepareAsync(Settings settings, Action<string> progress, CancellationToken token)
    {
        var root = Settings.VmDirectory;
        Trace.WriteLine($"VmImage.PrepareAsync enter: {root}, diskGb={settings.DiskGb}, qemu {settings.QemuPath}");
        var watch = Stopwatch.StartNew();
        Directory.CreateDirectory(root);
        if (File.Exists(Path.Combine(root, "ready.txt")))
        {
            Trace.WriteLine("VmImage.PrepareAsync exit: already prepared (ready.txt)");
            return;
        }
        var iso = Path.Combine(root, "tinycore.iso");
        if (!File.Exists(iso))
        {
            Trace.WriteLine($"VmImage.PrepareAsync: downloading {ImageUrl}");
            progress(Loc.Text("Downloading the 42 MB Linux desktop…"));
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            await using var source = await http.GetStreamAsync(ImageUrl, token);
            await using (var target = File.Create(iso + ".download")) await source.CopyToAsync(target, token);
            File.Move(iso + ".download", iso, true);
            Trace.WriteLine($"VmImage.PrepareAsync: downloaded {new FileInfo(iso).Length} bytes after {watch.Elapsed.TotalSeconds:0}s");
        }
        else
        {
            Trace.WriteLine($"VmImage.PrepareAsync: reusing {iso}");
        }
        using (var input = File.OpenRead(iso))
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, token));
            if (!hash.Equals(ImageSha256, StringComparison.OrdinalIgnoreCase))
            {
                Trace.TraceError($"VmImage.PrepareAsync: tinycore.iso checksum {hash} doesn't match the expected one");
                throw new IOException(Loc.Text("The Linux download checksum did not match. Remove tinycore.iso and retry."));
            }
        }
        Trace.WriteLine("VmImage.PrepareAsync: ISO verified; extracting and building the initrds");
        progress(Loc.Text("Preparing the guest boot image…"));
        var extracted = Path.Combine(root, "system");
        Directory.CreateDirectory(extracted);
        await RunAsync(Path.Combine(Environment.SystemDirectory, "tar.exe"), root, token, "-xf", iso, "-C", extracted);
        var original = Path.Combine(extracted, "boot", "corepure64.gz");
        BuildInitrd(original, Path.Combine(root, "guest.gz"), new Dictionary<string, byte[]>
        {
            ["etc/inittab"] = Encoding.UTF8.GetBytes(Inittab)
        });
        BuildInitrd(original, Path.Combine(root, "provision.gz"), new Dictionary<string, byte[]>
        {
            ["opt/bootlocal.sh"] = Encoding.UTF8.GetBytes(ProvisionScript)
        });
        var disk = Path.Combine(root, "desktop.qcow2");
        if (File.Exists(disk))
        {
            Trace.TraceError($"VmImage.PrepareAsync: an unfinished {disk} already exists; refusing to overwrite it");
            throw new IOException(Loc.Text("An unfinished desktop disk already exists. Keep it for recovery; move it aside before retrying initial setup."));
        }
        await RunAsync(Path.Combine(Path.GetDirectoryName(settings.QemuPath)!, "qemu-img.exe"), root, token, "create", "-f", "qcow2", disk, settings.DiskGb + "G");
        progress(Loc.Text("Formatting the new guest disk and installing the desktop…"));
        var info = new ProcessStartInfo(settings.QemuPath) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-accel", "tcg,thread=multi", "-cpu", "max", "-smp", "2", "-m", "1024", "-drive", "file=desktop.qcow2,format=qcow2,if=ide", "-kernel", "system/boot/vmlinuz64", "-initrd", "provision.gz", "-append", "text base norestore loglevel=3 console=ttyS0", "-cdrom", "tinycore.iso", "-nic", "none", "-display", "none", "-serial", "file:provision.log", "-no-reboot" }) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException(Loc.Text("QEMU could not start."));
        Trace.WriteLine($"VmImage.PrepareAsync: provisioning QEMU started, pid {process.Id}");
        var provisionWatch = Stopwatch.StartNew();
        using var provisionTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        provisionTimeout.CancelAfter(TimeSpan.FromMinutes(3));
        try { await process.WaitForExitAsync(provisionTimeout.Token); }
        catch (Exception ex)
        {
            Trace.TraceError($"VmImage.PrepareAsync: provisioning didn't finish after {provisionWatch.Elapsed.TotalSeconds:0}s ({ex.GetType().Name}); stopping QEMU");
            if (!process.HasExited) process.Kill(true);
            throw;
        }
        if (process.ExitCode != 0 || !File.ReadAllText(Path.Combine(root, "provision.log")).Contains(GuestNames.ProvisionSucceeded))
        {
            Trace.TraceError($"VmImage.PrepareAsync: provisioning failed, QEMU exit code {process.ExitCode} after {provisionWatch.Elapsed.TotalSeconds:0}s; see provision.log");
            throw new IOException(Loc.Text("Linux disk setup failed. See Vm/provision.log."));
        }
        await File.WriteAllTextAsync(Path.Combine(root, "ready.txt"), "Tiny Core 17.1; PersonaBot guest disk v1", token);
        Trace.WriteLine($"VmImage.PrepareAsync exit: prepared after {watch.Elapsed.TotalSeconds:0}s");
    }
    /// <summary>Runs a tool (qemu-img) to completion and returns what it printed; throws with its error text if it fails.</summary>
    internal static async Task<string> RunAsync(string executable, string directory, CancellationToken token, params string[] args)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        Trace.WriteLine($"VmImage.RunAsync enter: {Path.GetFileName(executable)} {string.Join(' ', args)} in {directory}");
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(info) ?? throw new IOException(Loc.Format("Could not start {0}", Path.GetFileName(executable)));
        var stderr = process.StandardError.ReadToEndAsync(token);
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        try { await process.WaitForExitAsync(token); }
        catch (Exception ex)
        {
            Trace.TraceWarning($"VmImage.RunAsync: {Path.GetFileName(executable)} interrupted after {watch.Elapsed.TotalSeconds:0}s ({ex.GetType().Name}); killing it");
            if (!process.HasExited) process.Kill(true);
            throw;
        }
        var output = await stdout;
        if (process.ExitCode != 0)
        {
            var errorText = await stderr;
            Trace.TraceError($"VmImage.RunAsync: {Path.GetFileName(executable)} exited with code {process.ExitCode}: {errorText.Trim()}");
            throw new IOException(errorText);
        }
        Trace.WriteLine($"VmImage.RunAsync exit: {Path.GetFileName(executable)} succeeded in {watch.Elapsed.TotalSeconds:0.0}s, {output.Length} characters of output");
        return output;
    }
    public static void BuildInitrd(string source, string destination, IReadOnlyDictionary<string, byte[]> replacements)
    {
        Trace.WriteLine($"VmImage.BuildInitrd enter: {source} -> {destination}, replacing [{string.Join(", ", replacements.Keys)}]");
        using var input = File.OpenRead(source);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        gzip.CopyTo(raw);
        var bytes = raw.ToArray();
        var offset = 0;
        while (true)
        {
            if (offset + 110 > bytes.Length || Encoding.ASCII.GetString(bytes, offset, 6) != "070701")
            {
                Trace.TraceError($"VmImage.BuildInitrd: no newc cpio header at offset {offset} of {bytes.Length}");
                throw new IOException("Unsupported Linux initrd archive.");
            }
            var length = int.Parse(Encoding.ASCII.GetString(bytes, offset + 54, 8), NumberStyles.HexNumber);
            var nameLength = int.Parse(Encoding.ASCII.GetString(bytes, offset + 94, 8), NumberStyles.HexNumber);
            var name = Encoding.UTF8.GetString(bytes, offset + 110, nameLength - 1);
            if (name == "TRAILER!!!") break;
            offset = (offset + 110 + nameLength + 3) & ~3;
            offset = (offset + length + 3) & ~3;
        }
        using var archive = new MemoryStream();
        archive.Write(bytes, 0, offset);
        void Add(string name, byte[] data, int mode)
        {
            var encodedName = Encoding.UTF8.GetBytes(name + "\0");
            int[] fields = [999999, mode, 0, 0, 1, 0, data.Length, 0, 0, 0, 0, encodedName.Length, 0];
            archive.Write(Encoding.ASCII.GetBytes("070701" + string.Concat(fields.Select(x => x.ToString("x8")))));
            archive.Write(encodedName);
            while (archive.Length % 4 != 0) archive.WriteByte(0);
            archive.Write(data);
            while (archive.Length % 4 != 0) archive.WriteByte(0);
        }
        foreach (var replacement in replacements) Add(replacement.Key, replacement.Value, 0x81ed);
        Add("TRAILER!!!", [], 0);
        using var output = File.Create(destination);
        using var compressed = new GZipStream(output, CompressionLevel.Fastest);
        archive.Position = 0;
        archive.CopyTo(compressed);
        Trace.WriteLine($"VmImage.BuildInitrd exit: {destination}, {archive.Length} bytes uncompressed (original archive {offset} of {bytes.Length})");
    }
    internal const string Inittab = """
        ::sysinit:/etc/init.d/rcS
        tty1::respawn:/sbin/getty -nl /sbin/autologin 38400 tty1
        ttyS1::respawn:/sbin/getty -n -l /bin/sh 115200 ttyS1
        ::restart:/etc/init.d/rc.shutdown
        ::restart:/sbin/init
        ::ctrlaltdel:/sbin/reboot
        ::shutdown:/etc/init.d/rc.shutdown

        """;
    private static string ProvisionScript => $$"""
        #!/bin/sh
        exec >/dev/ttyS0 2>&1
        set -e
        [ -z "$(blkid /dev/sda1)" ]
        printf 'o\nn\np\n1\n\n\nw\n' | fdisk /dev/sda
        sleep 2
        mkfs.ext4 -F -L PersonaBot /dev/sda1
        mkdir -p /mnt/sda1 /mnt/cdrom
        mount /dev/sda1 /mnt/sda1
        mount /dev/sr0 /mnt/cdrom
        cp -a /mnt/cdrom/cde /mnt/sda1/tce
        cp -a /home /opt /mnt/sda1/
        chown -R tc:staff /mnt/sda1/home /mnt/sda1/tce
        chmod -R u+rwX /mnt/sda1/tce
        printf 'etc/hostname\n' >/mnt/sda1/opt/.filetool.lst
        printf '#!/bin/sh\necho {{GuestNames.BootReady}} > /dev/ttyS0\n' >/mnt/sda1/opt/bootlocal.sh
        mkdir -p /mnt/sda1{{GuestNames.BrowserProfile("/home/tc")}}
        cat >/mnt/sda1/home/tc/.mozilla/firefox/profiles.ini <<'END'
        [Profile0]
        Name=PersonaBot
        IsRelative=1
        Path={{GuestNames.BrowserProfileName}}
        Default=1
        [General]
        StartWithLastProfile=1
        END
        cat >/mnt/sda1{{GuestNames.BrowserProfile("/home/tc")}}/user.js <<'END'
        user_pref("network.proxy.type", 0);
        END
        chown -R tc:staff /mnt/sda1/home
        sync
        echo {{GuestNames.ProvisionSucceeded}}
        poweroff

        """;
}
