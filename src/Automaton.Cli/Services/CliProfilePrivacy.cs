namespace Automaton.Cli.Services;

/// <summary>Unix profile data needs a private directory boundary; never chmod a user-selected existing directory.</summary>
internal static class CliProfilePrivacy
{
    private const UnixFileMode PublicBits = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    internal static string? Reason(string directory)
    {
        if (OperatingSystem.IsWindows()) return null;
        var physical = ResolveDirectory(directory);
        if (!PrivateBoundary(physical))
            return "The CLI profile is accessible to other Unix users. Use a private directory (chmod 700 after reviewing its path), or back up and restore into a new private profile. Existing directory permissions were not changed.";
        // A private lexical parent does not protect a database/cache redirected
        // into a public directory. Preserve links whose actual target is private.
        foreach (var name in new[] { "configcli.db", "configcli.db-wal", "configcli.db-shm", "configcli.db-journal", "configcli.search.db", "configcli.search.db-wal", "configcli.search.db-shm", "configcli.search.db-journal", "master-cert.pfx", "attachments" })
        {
            FileSystemInfo info = name == "attachments" ? new DirectoryInfo(Path.Combine(directory, name)) : new FileInfo(Path.Combine(directory, name));
            if (info.LinkTarget == null) continue;
            var target = info.ResolveLinkTarget(true);
            if (target == null || !target.Exists) return "A profile database/cache link has no available target. Repair it before writing profile data.";
            var targetDirectory = (target.Attributes & FileAttributes.Directory) != 0 ? target.FullName : Path.GetDirectoryName(target.FullName)!;
            if (!PrivateBoundary(ResolveDirectory(targetDirectory)))
                return "A profile database/cache link points into a public directory. Move its target into a private directory before writing profile data.";
        }
        return null;
    }

    private static string ResolveDirectory(string directory)
    {
        var absolute = Path.GetFullPath(directory);
        var physical = Path.GetPathRoot(absolute)!;
        foreach (var segment in absolute[physical.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = new DirectoryInfo(Path.Combine(physical, segment));
            physical = next.ResolveLinkTarget(true)?.FullName ?? next.FullName;
        }
        return physical;
    }

    private static bool PrivateBoundary(string directory)
    {
        if (OperatingSystem.IsWindows()) return true;
        for (string? current = directory; current != null; current = Path.GetDirectoryName(current))
            if ((File.GetUnixFileMode(current) & PublicBits) == 0) return true;
        return false;
    }
}
