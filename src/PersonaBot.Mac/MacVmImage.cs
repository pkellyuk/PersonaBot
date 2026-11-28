using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PersonaBot.Mac;

public static class MacVmImage
{
    public const string ImageName = "debian-13-genericcloud-arm64.qcow2";
    public const string ImageBaseUrl = "https://cloud.debian.org/images/cloud/trixie/latest/";
    private static readonly SemaphoreSlim PrepareGate = new(1);

    public static async Task PrepareAsync(Settings settings, Action<string> status, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(status);
        MacLog.Write("MacVmImage.PrepareAsync enter");
        await PrepareGate.WaitAsync(token);
        try
        {
            Directory.CreateDirectory(Settings.VmDirectory);
            // Prevent another app/smoke process from replacing seed/disk files during preparation.
            using var preparationLock = new FileStream(Path.Combine(Settings.VmDirectory, "prepare.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var runtimeLock = new FileStream(Path.Combine(Settings.VmDirectory, "runtime.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var disk = Path.Combine(Settings.VmDirectory, "desktop.qcow2");
            if (!File.Exists(disk))
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
                status(Loc.Text("Downloading Debian's SHA-512 manifest…"));
                var manifest = await client.GetStringAsync(ImageBaseUrl + "SHA512SUMS", token);
                var checksum = ReadChecksum(manifest, ImageName);
                var source = Path.Combine(Settings.VmDirectory, ImageName);
                if (!File.Exists(source) || !await VerifyChecksumAsync(source, checksum, token))
                {
                    status(Loc.Text("Downloading ARM64 Debian 13 (about 330 MB)…"));
                    var partial = source + ".partial";
                    using (var response = await client.GetAsync(ImageBaseUrl + ImageName, HttpCompletionOption.ResponseHeadersRead, token))
                    {
                        response.EnsureSuccessStatusCode();
                        await using var destination = File.Create(partial);
                        await response.Content.CopyToAsync(destination, token);
                    }
                    if (!await VerifyChecksumAsync(partial, checksum, token))
                    {
                        File.Delete(partial);
                        throw new IOException(Loc.Text("Debian image SHA-512 mismatch. No VM disk was created; retry setup."));
                    }
                    File.Move(partial, source, true);
                }
                status(Loc.Text("Creating your persistent Debian disk…"));
                var qemuImg = Path.Combine(Path.GetDirectoryName(settings.QemuPath)!, "qemu-img");
                var temporaryDisk = disk + ".partial";
                await MacProcess.RunAsync(qemuImg, ["convert", "-f", "qcow2", "-O", "qcow2", source, temporaryDisk], token);
                await MacProcess.RunAsync(qemuImg, ["resize", temporaryDisk, settings.DiskGb + "G"], token);
                File.Move(temporaryDisk, disk);
                await File.WriteAllTextAsync(Path.Combine(Settings.VmDirectory, "image.sha512"), checksum + "  " + ImageName + "\n", token);
            }
            var firmware = FirmwareDirectory(settings.QemuPath);
            var variables = Path.Combine(Settings.VmDirectory, "uefi-vars.fd");
            if (!File.Exists(variables))
            {
                var template = Path.Combine(firmware, "edk2-arm-vars.fd");
                File.Copy(template, variables + ".partial", true);
                File.Move(variables + ".partial", variables);
            }
            var seed = Path.Combine(Settings.VmDirectory, "seed.iso");
            var config = BuildCloudConfig();
            var revision = ConfigRevision(config);
            var revisionFile = Path.Combine(Settings.VmDirectory, "seed.revision");
            if (!File.Exists(seed) || !File.Exists(revisionFile) || (await File.ReadAllTextAsync(revisionFile, token)).Trim() != revision)
            {
                status(Loc.Text("Preparing first-boot desktop installation…"));
                var folder = Path.Combine(Settings.VmDirectory, "seed");
                Directory.CreateDirectory(folder);
                await File.WriteAllTextAsync(Path.Combine(folder, "meta-data"), "instance-id: personabot-mac-" + revision + "\nlocal-hostname: personabot\n", token);
                await File.WriteAllTextAsync(Path.Combine(folder, "user-data"), config, token);
                var pending = Path.Combine(Settings.VmDirectory, "seed-pending.iso");
                if (File.Exists(pending))
                {
                    File.Delete(pending);
                }
                await MacProcess.RunAsync("/usr/bin/hdiutil", ["makehybrid", "-iso", "-joliet", "-default-volume-name", "cidata", "-o", pending, folder], token);
                File.Move(pending, seed, true);
                await File.WriteAllTextAsync(revisionFile + ".tmp", revision + "\n", token);
                File.Move(revisionFile + ".tmp", revisionFile, true);
            }
            status(Loc.Text("Debian disk ready. First boot installs Firefox and may restart once…"));
            MacLog.Write("MacVmImage.PrepareAsync exit");
        }
        finally
        {
            PrepareGate.Release();
        }
    }

    public static string ConfigRevision(string config)
    {
        ArgumentNullException.ThrowIfNull(config);
        MacLog.Write("MacVmImage.ConfigRevision enter/exit");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(config))).ToLowerInvariant();
    }

    public static string FirmwareDirectory(string qemuPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(qemuPath);
        var directory = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(qemuPath)!, "..", "share", "qemu"));
        if (!File.Exists(Path.Combine(directory, "edk2-aarch64-code.fd")))
        {
            throw new FileNotFoundException(Loc.Format("QEMU's edk2-aarch64-code.fd firmware is missing under {0}", directory));
        }
        return directory;
    }

    public static string ReadChecksum(string manifest, string fileName)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        MacLog.Write("MacVmImage.ReadChecksum enter");
        foreach (var line in manifest.Split('\n'))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 2 && fields[1].TrimStart('*') == fileName && Regex.IsMatch(fields[0], "\\A[a-fA-F0-9]{128}\\z"))
            {
                MacLog.Write("MacVmImage.ReadChecksum exit");
                return fields[0];
            }
        }
        throw new IOException(Loc.Format("Debian's SHA512SUMS does not contain {0}. Retry later; the published image set may be updating.", fileName));
    }

    public static async Task<bool> VerifyChecksumAsync(string path, string expected, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(expected);
        MacLog.Write("MacVmImage.VerifyChecksumAsync enter");
        await using var stream = File.OpenRead(path);
        var digest = await SHA512.HashDataAsync(stream, token);
        var matches = Convert.ToHexString(digest).Equals(expected, StringComparison.OrdinalIgnoreCase);
        MacLog.Write("MacVmImage.VerifyChecksumAsync exit: " + matches);
        return matches;
    }

    public static string BuildCloudConfig()
    {
        MacLog.Write("MacVmImage.BuildCloudConfig enter");
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("PersonaBot.Mac.Guest.provision.sh")
            ?? throw new IOException(Loc.Text("The macOS guest provisioning script is missing."));
        using var reader = new StreamReader(stream);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(reader.ReadToEnd()));
        var result = """
            #cloud-config
            users:
              - name: DESKTOP_USER
                shell: /bin/bash
                lock_passwd: true
                groups: [video, render]
            ssh_pwauth: false
            disable_root: true
            package_update: true
            packages:
              - xserver-xorg
              - xinit
              - x11-xserver-utils
              - x11-utils
              - icewm
              - xterm
              - firefox-esr
              - xdotool
              - tesseract-ocr
              - tesseract-ocr-eng
              - fonts-dejavu-core
              - fontconfig
              - ca-certificates
              - curl
            write_files:
              - path: /usr/local/sbin/personabot-provision
                permissions: '0700'
                encoding: b64
                content: ENCODED_SCRIPT
            runcmd:
              - [/bin/bash, /usr/local/sbin/personabot-provision]
            power_state:
              mode: reboot
              delay: now
              timeout: 120
              condition: test -f PROVISIONED_MARKER
            """.Replace("ENCODED_SCRIPT", encoded, StringComparison.Ordinal).Replace("DESKTOP_USER", GuestNames.DesktopUser, StringComparison.Ordinal)
            .Replace("PROVISIONED_MARKER", GuestNames.ProvisionedMarker, StringComparison.Ordinal) + "\n";
        MacLog.Write("MacVmImage.BuildCloudConfig exit");
        return result;
    }
}
