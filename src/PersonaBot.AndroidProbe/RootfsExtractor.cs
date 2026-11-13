using System.Formats.Tar;
using System.IO.Compression;

namespace PersonaBot.AndroidProbe;

/// <summary>
/// Extracts a gzip-compressed rootfs tarball into app-private storage in managed code, so no
/// host tar or hard links are needed. Hard links become copies, device nodes and FIFOs are
/// skipped (proot binds the real /dev), and ownership is ignored (proot -0 fakes root).
/// </summary>
public static class RootfsExtractor
{
    public sealed record Summary(int Files, int Directories, int Symlinks, int HardLinks, int Skipped, long Bytes);

    public static Summary Extract(string archivePath, string destination)
    {
        if (string.IsNullOrWhiteSpace(archivePath))
        {
            throw new ArgumentException("An archive path is required.", nameof(archivePath));
        }
        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new ArgumentException("A destination is required.", nameof(destination));
        }
        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException("The rootfs archive is missing.", archivePath);
        }

        ProbeLog.Info($"RootfsExtractor.Extract enter: {archivePath} -> {destination}");
        var root = Path.GetFullPath(destination);
        Directory.CreateDirectory(root);
        int files = 0, directories = 0, symlinks = 0, hardLinks = 0, skipped = 0;
        long bytes = 0;
        var deferredHardLinks = new List<(string Path, string Target)>();

        using (var stream = File.OpenRead(archivePath))
        using (var gzip = new GZipStream(stream, CompressionMode.Decompress))
        using (var reader = new TarReader(gzip))
        {
            while (reader.GetNextEntry() is { } entry)
            {
                var target = SafePath(root, entry.Name);
                if (target == null)
                {
                    skipped++;
                    ProbeLog.Error("  skipped unsafe entry name: " + entry.Name);
                    continue;
                }

                switch (entry.EntryType)
                {
                    case TarEntryType.Directory:
                        Directory.CreateDirectory(target);
                        TrySetMode(target, entry.Mode | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        directories++;
                        break;
                    case TarEntryType.RegularFile:
                    case TarEntryType.V7RegularFile:
                    case TarEntryType.ContiguousFile:
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        DeleteExisting(target);
                        using (var output = File.Create(target))
                        {
                            entry.DataStream?.CopyTo(output);
                            bytes += output.Length;
                        }
                        TrySetMode(target, entry.Mode | UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        files++;
                        break;
                    case TarEntryType.SymbolicLink:
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        DeleteExisting(target);
                        File.CreateSymbolicLink(target, entry.LinkName);
                        symlinks++;
                        break;
                    case TarEntryType.HardLink:
                        var linkTarget = SafePath(root, entry.LinkName);
                        if (linkTarget == null)
                        {
                            skipped++;
                            ProbeLog.Error($"  skipped unsafe hard link: {entry.Name} -> {entry.LinkName}");
                            break;
                        }
                        deferredHardLinks.Add((target, linkTarget));
                        break;
                    default:
                        skipped++;
                        break;
                }
            }
        }

        foreach (var (path, linkTarget) in deferredHardLinks)
        {
            if (!File.Exists(linkTarget))
            {
                skipped++;
                ProbeLog.Error($"  hard link target missing: {path} -> {linkTarget}");
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            DeleteExisting(path);
            File.Copy(linkTarget, path);
            TrySetMode(path, File.GetUnixFileMode(linkTarget));
            hardLinks++;
        }

        var summary = new Summary(files, directories, symlinks, hardLinks, skipped, bytes);
        ProbeLog.Info($"RootfsExtractor.Extract exit: {summary}");
        return summary;
    }

    private static string? SafePath(string root, string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }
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

    private static void TrySetMode(string path, UnixFileMode mode)
    {
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch (Exception ex)
        {
            ProbeLog.Error($"  chmod failed for {path}: {ex.Message}");
        }
    }
}
