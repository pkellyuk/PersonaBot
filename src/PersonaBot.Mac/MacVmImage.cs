using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace PersonaBot.Mac;

public static class MacVmImage
{
    public const string ImageName = "debian-13-genericcloud-arm64.qcow2";
    public const string ImageBaseUrl = "https://cloud.debian.org/images/cloud/trixie/latest/";
    private sealed record CloudImage(string BaseUrl, string Name, string Manifest, int HashLength);

    private static CloudImage? ImageFor(string distribution, string architecture) => architecture != "aarch64" ? null : distribution switch
    {
        "debian-13" => new(ImageBaseUrl, ImageName, "SHA512SUMS", 128),
        "ubuntu-24.04" => new("https://cloud-images.ubuntu.com/minimal/releases/noble/release/",
            "ubuntu-24.04-minimal-cloudimg-arm64.img", "SHA256SUMS", 64),
        _ => null
    };

    internal static bool Supports(string distribution, string architecture) => ImageFor(distribution, architecture) != null;

    public static async Task PrepareAsync(Machine machine, Settings settings, Action<string> status, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(status);
        MacLog.Write("MacVmImage.PrepareAsync enter");
        var image = ImageFor(machine.Distribution, machine.Architecture)
            ?? throw new ArgumentException("Unsupported Mac guest.", nameof(machine));
        var directory = machine.Folder;
        Directory.CreateDirectory(directory);
        // Prevent another app/smoke process from replacing seed/disk files during preparation.
        using var preparationLock = new FileStream(Path.Combine(directory, "prepare.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var runtimeLock = new FileStream(Path.Combine(directory, "runtime.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var disk = Path.Combine(directory, "desktop.qcow2");
        if (!File.Exists(disk))
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            status(Loc.Text("Downloading the Linux image checksums…"));
            var manifest = await client.GetStringAsync(image.BaseUrl + image.Manifest, token);
            var checksum = ReadChecksum(manifest, image.Name, image.HashLength);
            var source = Path.Combine(directory, image.Name);
            if (!File.Exists(source) || !await VerifyChecksumAsync(source, checksum, token))
            {
                status(Loc.Format("Downloading {0}…", machine.Name));
                var partial = source + ".partial";
                using (var response = await client.GetAsync(image.BaseUrl + image.Name, HttpCompletionOption.ResponseHeadersRead, token))
                {
                    response.EnsureSuccessStatusCode();
                    await using var destination = File.Create(partial);
                    await response.Content.CopyToAsync(destination, token);
                }
                if (!await VerifyChecksumAsync(partial, checksum, token))
                {
                    File.Delete(partial);
                    throw new IOException(Loc.Text("Linux image checksum mismatch. No VM disk was created; retry setup."));
                }
                File.Move(partial, source, true);
            }
            status(Loc.Text("Creating your persistent Linux disk…"));
            var qemuImg = Path.Combine(Path.GetDirectoryName(settings.QemuPath)!, "qemu-img");
            var temporaryDisk = disk + ".partial";
            await MacProcess.RunAsync(qemuImg, ["convert", "-f", "qcow2", "-O", "qcow2", source, temporaryDisk], token);
            await MacProcess.RunAsync(qemuImg, ["resize", temporaryDisk, settings.DiskGb + "G"], token);
            File.Move(temporaryDisk, disk);
            await File.WriteAllTextAsync(Path.Combine(directory, (image.HashLength == 64 ? "image.sha256" : "image.sha512")), checksum + "  " + image.Name + "\n", token);
        }
        var firmware = FirmwareDirectory(settings.QemuPath);
        var variables = Path.Combine(directory, "uefi-vars.fd");
        if (!File.Exists(variables))
        {
            var template = Path.Combine(firmware, "edk2-arm-vars.fd");
            File.Copy(template, variables + ".partial", true);
            File.Move(variables + ".partial", variables);
        }
        var seed = Path.Combine(directory, "seed.iso");
        var config = BuildCloudConfig(machine.Distribution, machine.DesktopUser);
        var revision = ConfigRevision(config);
        var revisionFile = Path.Combine(directory, "seed.revision");
        if (!File.Exists(seed) || !File.Exists(revisionFile) || (await File.ReadAllTextAsync(revisionFile, token)).Trim() != revision)
        {
            status(Loc.Text("Preparing first-boot desktop installation…"));
            var folder = Path.Combine(directory, "seed");
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "meta-data"), "instance-id: personabot-mac-" + revision + "\nlocal-hostname: personabot\n", token);
            await File.WriteAllTextAsync(Path.Combine(folder, "user-data"), config, token);
            var pending = Path.Combine(directory, "seed-pending.iso");
            if (File.Exists(pending))
            {
                File.Delete(pending);
            }
            await MacProcess.RunAsync("/usr/bin/hdiutil", ["makehybrid", "-iso", "-joliet", "-default-volume-name", "cidata", "-o", pending, folder], token);
            File.Move(pending, seed, true);
            await File.WriteAllTextAsync(revisionFile + ".tmp", revision + "\n", token);
            File.Move(revisionFile + ".tmp", revisionFile, true);
        }
        status(Loc.Text("Linux disk ready. First boot installs Firefox and may restart once…"));
        MacLog.Write("MacVmImage.PrepareAsync exit");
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

    public static string ReadChecksum(string manifest, string fileName, int hashLength = 128)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        MacLog.Write("MacVmImage.ReadChecksum enter");
        foreach (var line in manifest.Split('\n'))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 2 && fields[1].TrimStart('*') == fileName && fields[0].Length == hashLength && fields[0].All(Uri.IsHexDigit))
            {
                MacLog.Write("MacVmImage.ReadChecksum exit");
                return fields[0];
            }
        }
        throw new IOException(Loc.Format("The checksum manifest does not contain {0}. Retry later; the published image set may be updating.", fileName));
    }

    public static async Task<bool> VerifyChecksumAsync(string path, string expected, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(expected);
        MacLog.Write("MacVmImage.VerifyChecksumAsync enter");
        await using var stream = File.OpenRead(path);
        var digest = expected.Length == 64 ? await SHA256.HashDataAsync(stream, token) : await SHA512.HashDataAsync(stream, token);
        var matches = Convert.ToHexString(digest).Equals(expected, StringComparison.OrdinalIgnoreCase);
        MacLog.Write("MacVmImage.VerifyChecksumAsync exit: " + matches);
        return matches;
    }

    public static string BuildCloudConfig(string distribution = "debian-13", string desktopUser = GuestNames.DesktopUser)
    {
        MacLog.Write("MacVmImage.BuildCloudConfig enter");
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("PersonaBot.Mac.Guest.provision.sh")
            ?? throw new IOException(Loc.Text("The macOS guest provisioning script is missing."));
        using var reader = new StreamReader(stream);
        var user = GuestNames.CheckUser(desktopUser);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(reader.ReadToEnd().Replace("#PERSONABOT_DESKTOP_USER#", user, StringComparison.Ordinal)));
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
              - sudo
            BROWSER_PACKAGES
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
            """.Replace("ENCODED_SCRIPT", encoded, StringComparison.Ordinal).Replace("DESKTOP_USER", user, StringComparison.Ordinal)
            .Replace("BROWSER_PACKAGES", distribution == "ubuntu-24.04" ? "  - gpg" : "  - firefox-esr", StringComparison.Ordinal)
            .Replace("PROVISIONED_MARKER", GuestNames.ProvisionedMarker, StringComparison.Ordinal) + "\n";
        MacLog.Write("MacVmImage.BuildCloudConfig exit");
        return result;
    }
}
