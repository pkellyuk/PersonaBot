using System.Formats.Tar;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SharpCompress.Compressors.Xz;

namespace PersonaBot.Android.Proot;

/// <summary>
/// First-run setup of the Linux desktop: downloads the current Debian 13 (trixie) container rootfs
/// from images.linuxcontainers.org, checks it against the build's SHA256SUMS, unpacks it into
/// app-private storage and installs Xvfb, IceWM, Firefox ESR, xdotool and Tesseract inside it.
/// </summary>
public sealed class RootfsInstaller
{
    private const string ImageServer = "https://images.linuxcontainers.org";
    private const long RequiredFreeBytes = 2_500L * 1024 * 1024;
    private readonly ProotHost _host;
    private readonly Func<string, Stream> _openAsset;

    /// <param name="openAsset">Opens a packaged guest script by name ("provision.sh").</param>
    public RootfsInstaller(ProotHost host, Func<string, Stream> openAsset)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _openAsset = openAsset ?? throw new ArgumentNullException(nameof(openAsset));
    }

    public static string DebianArchitecture => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "amd64",
        Architecture.Arm64 => "arm64",
        var other => throw new PlatformNotSupportedException(Loc.Format("PersonaBot's Linux desktop needs a 64-bit x86 or ARM device, not {0}.", other))
    };

    public async Task EnsureAsync(Action<string> status, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(status);
        PersonaBotLog.Info($"RootfsInstaller.EnsureAsync enter: installed={_host.IsInstalled}");
        if (_host.IsInstalled)
        {
            await InstallScriptsAsync(token);
            PersonaBotLog.Info("RootfsInstaller.EnsureAsync exit: already installed");
            return;
        }

        Directory.CreateDirectory(_host.LinuxDirectory);
        // The full download, unpack and package install needs about 2.5 GB; finishing the package
        // install on an unpacked rootfs needs about 1 GB.
        var unpacked = Directory.Exists(Path.Combine(_host.RootfsDirectory, "usr"));
        var required = unpacked ? RequiredFreeBytes / 2.5 : RequiredFreeBytes;
        var free = new global::Android.OS.StatFs(_host.LinuxDirectory).AvailableBytes;
        if (free < required)
        {
            throw new IOException(Loc.Format("The Linux desktop needs about {0:0.#} GB free; this device has {1} MB.", required / (1024 * 1024 * 1024), free / (1024 * 1024)));
        }

        if (!unpacked)
        {
            var archive = await DownloadAsync(status, token);
            status(Loc.Text("Unpacking Linux…"));
            await Task.Run(() => Extract(archive, _host.RootfsDirectory), token);
            File.Delete(archive);
        }

        await InstallScriptsAsync(token);
        WriteResolver(["8.8.8.8", "1.1.1.1"]);
        status(Loc.Text("Installing the desktop and Firefox inside Linux. This takes a few minutes…"));
        var (code, output) = await _host.RunAsync("sh " + GuestNames.StateFolder + "/provision.sh", TimeSpan.FromMinutes(45), token);
        PersonaBotLog.Info("RootfsInstaller: provision output tail: " + Tail(output, 1500));
        var marker = HostPath(GuestNames.ProvisionedMarker);
        if (code != 0 || !File.Exists(marker))
        {
            throw new IOException(Loc.Format("Installing the Linux desktop failed (exit {0}): {1}", code, Tail(output, 600)));
        }
        await File.WriteAllTextAsync(_host.ReadyMarker, "Debian 13 " + DebianArchitecture + "; PersonaBot guest v1", token);
        PersonaBotLog.Info("RootfsInstaller.EnsureAsync exit: installed");
    }

    /// <summary>A path inside the Linux tree as a path on the device.</summary>
    private string HostPath(string guestPath) => Path.Combine(_host.RootfsDirectory, guestPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Writes the guest's DNS servers; Android has no resolv.conf to share.</summary>
    public void WriteResolver(IReadOnlyList<string> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);
        var etc = Path.Combine(_host.RootfsDirectory, "etc");
        Directory.CreateDirectory(etc);
        var path = Path.Combine(etc, "resolv.conf");
        var info = new FileInfo(path);
        if (info.LinkTarget != null)
        {
            info.Delete();
        }
        var lines = servers.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => "nameserver " + s.Trim()).DefaultIfEmpty("nameserver 8.8.8.8");
        File.WriteAllText(path, string.Join('\n', lines) + "\n");
    }

    private async Task InstallScriptsAsync(CancellationToken token)
    {
        var target = HostPath(GuestNames.StateFolder);
        Directory.CreateDirectory(target);
        foreach (var name in new[] { "provision.sh", "desktop.sh" })
        {
            await using var source = _openAsset(name);
            await using var output = File.Create(Path.Combine(target, name));
            await source.CopyToAsync(output, token);
        }
    }

    private async Task<string> DownloadAsync(Action<string> status, CancellationToken token)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        status(Loc.Text("Finding the current Debian image…"));
        var index = await http.GetStringAsync(ImageServer + "/meta/1.0/index-system", token);
        var entry = index.Split('\n')
            .Select(line => line.Split(';'))
            .LastOrDefault(f => f.Length >= 6 && f[0] == "debian" && f[1] == "trixie" && f[2] == DebianArchitecture && f[3] == "default")
            ?? throw new IOException(Loc.Format("images.linuxcontainers.org lists no Debian trixie {0} image.", DebianArchitecture));
        var directory = ImageServer + entry[5].TrimEnd('/');
        PersonaBotLog.Info("RootfsInstaller: image " + directory);

        var sums = await http.GetStringAsync(directory + "/SHA256SUMS", token);
        var expected = sums.Split('\n').Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(p => p.Length == 2 && p[1] == "rootfs.tar.xz")?[0]
            ?? throw new IOException(Loc.Text("The image's SHA256SUMS has no rootfs.tar.xz entry."));

        var target = Path.Combine(_host.LinuxDirectory, "rootfs.tar.xz");
        using var response = await http.GetAsync(directory + "/rootfs.tar.xz", HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? 0;
        await using (var input = await response.Content.ReadAsStreamAsync(token))
        await using (var output = File.Create(target))
        {
            var buffer = new byte[1 << 16];
            long done = 0;
            var lastPercent = -1;
            int read;
            while ((read = await input.ReadAsync(buffer, token)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), token);
                done += read;
                var percent = total > 0 ? (int)(done * 100 / total) : -1;
                if (percent != lastPercent && percent % 5 == 0)
                {
                    lastPercent = percent;
                    status(Loc.Format("Downloading Linux… {0}% of {1} MB", percent, total / (1024 * 1024)));
                }
            }
        }

        status(Loc.Text("Checking the download…"));
        await using (var check = File.OpenRead(target))
        {
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(check, token));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(target);
                throw new IOException(Loc.Text("The Linux download did not match its published checksum. Try setup again."));
            }
        }
        PersonaBotLog.Info("RootfsInstaller: rootfs verified sha256=" + expected);
        return target;
    }

    /// <summary>
    /// Unpacks in managed code: hard links become copies, device nodes are skipped (proot binds the
    /// real /dev) and ownership is ignored (proot -0 fakes root). Entries escaping the rootfs are refused.
    /// </summary>
    public static void Extract(string archivePath, string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        PersonaBotLog.Info($"RootfsInstaller.Extract enter: {archivePath} -> {destination}");
        var root = Path.GetFullPath(destination);
        Directory.CreateDirectory(root);
        var hardLinks = new List<(string Path, string Target)>();
        int files = 0, links = 0, skipped = 0;
        using (var stream = File.OpenRead(archivePath))
        using (var xz = new XZStream(stream))
        using (var reader = new TarReader(xz))
        {
            while (reader.GetNextEntry() is { } entry)
            {
                var target = SafePath(root, entry.Name);
                if (target == null)
                {
                    skipped++;
                    continue;
                }
                switch (entry.EntryType)
                {
                    case TarEntryType.Directory:
                        Directory.CreateDirectory(target);
                        SetMode(target, entry.Mode | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        break;
                    case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        DeleteExisting(target);
                        using (var output = File.Create(target))
                        {
                            entry.DataStream?.CopyTo(output);
                        }
                        SetMode(target, entry.Mode | UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        files++;
                        break;
                    case TarEntryType.SymbolicLink:
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        DeleteExisting(target);
                        File.CreateSymbolicLink(target, entry.LinkName);
                        links++;
                        break;
                    case TarEntryType.HardLink when SafePath(root, entry.LinkName) is { } linkTarget:
                        hardLinks.Add((target, linkTarget));
                        break;
                    default:
                        skipped++;
                        break;
                }
            }
        }
        foreach (var (path, linkTarget) in hardLinks.Where(h => File.Exists(h.Target)))
        {
            DeleteExisting(path);
            File.Copy(linkTarget, path);
            SetMode(path, File.GetUnixFileMode(linkTarget));
        }
        PersonaBotLog.Info($"RootfsInstaller.Extract exit: files={files} symlinks={links} hardlinks={hardLinks.Count} skipped={skipped}");
    }

    private static string? SafePath(string root, string name)
    {
        var relative = name.TrimStart('/');
        if (relative.StartsWith("./", StringComparison.Ordinal))
        {
            relative = relative[2..];
        }
        if (relative.Length == 0 || relative == ".")
        {
            return root;
        }
        var full = Path.GetFullPath(Path.Combine(root, relative));
        return full == root || full.StartsWith(root + "/", StringComparison.Ordinal) ? full : null;
    }

    private static void DeleteExisting(string path)
    {
        var info = new FileInfo(path);
        if (info.Exists || info.LinkTarget != null)
        {
            info.Delete();
        }
    }

    private static void SetMode(string path, UnixFileMode mode)
    {
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch (Exception ex)
        {
            PersonaBotLog.Warn($"RootfsInstaller: chmod {path}: {ex.Message}");
        }
    }

    private static string Tail(string text, int length) => text.Length <= length ? text : text[^length..];
}
