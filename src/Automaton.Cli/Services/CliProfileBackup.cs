using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Diagnostics;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

internal sealed record CliBackupAsset(string Path, long Bytes, string Sha256);
internal sealed record CliBackupManifest(int Version, string Product, DateTimeOffset CreatedUtc, IReadOnlyList<CliBackupAsset> Assets);
internal sealed record CliBackupResult(string Directory, int Files, long Bytes);

/// <summary>Storage boundaries for exercising partial writes and failed publication without filling the user's disk.</summary>
internal class CliProfileBackupIo
{
    internal static readonly CliProfileBackupIo Default = new();
    internal virtual FileStream CreateFile(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
    internal virtual int StepDatabaseBackup(SQLitePCL.sqlite3_backup backup, int pages) => SQLitePCL.raw.sqlite3_backup_step(backup, pages);
    internal virtual void Publish(string stage, string destination) => Directory.Move(stage, destination);
}

/// <summary>Cold CLI snapshots; never initializes application services or migrates the source.</summary>
internal static partial class CliProfileBackup
{
    internal const string ManifestName = "cli-profile-backup.json";
    internal const int MaximumFiles = 100_000;
    internal const long MaximumFileBytes = 8L * 1024 * 1024 * 1024;
    internal const long MaximumTotalBytes = 64L * 1024 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    [GeneratedRegex("^attachments/[A-Za-z0-9_.-]{1,180}$", RegexOptions.CultureInvariant)]
    private static partial Regex AttachmentPath();

    internal static Task<CliBackupResult> BackupAsync(string source, string destination, CancellationToken token)
        => BackupAsync(source, destination, token, CliProfileBackupIo.Default);

    internal static async Task<CliBackupResult> BackupAsync(string source, string destination, CancellationToken token, CliProfileBackupIo io)
    {
        token.ThrowIfCancellationRequested();
        source = Absolute(source); destination = Absolute(destination); Separate(source, destination);
        CheckAncestors(source); CheckAncestors(destination);
        if (!File.Exists(Path.Combine(source, "configcli.db"))) throw new ArgumentException("The source profile has no configcli.db to back up.");
        using var lease = CliProfileSession.Acquire(source);
        var stage = PrepareDestination(destination);
        try
        {
            var inputs = Inputs(source, token);
            var database = Path.Combine(stage, "configcli.db");
            token.ThrowIfCancellationRequested();
            // SQLite's backup API includes committed WAL content without copying
            // transient WAL/SHM files or importing/migrating application settings.
            using (var input = Connection(Path.Combine(source, "configcli.db"), SqliteOpenMode.ReadOnly))
            using (var output = Connection(database, SqliteOpenMode.ReadWriteCreate))
            {
                input.Open(); output.Open();
                using var pages = input.CreateCommand(); pages.CommandText = "PRAGMA page_count"; var count = Convert.ToInt64(pages.ExecuteScalar());
                pages.CommandText = "PRAGMA page_size"; var size = Convert.ToInt64(pages.ExecuteScalar());
                if (size <= 0 || count > MaximumFileBytes / size) throw new IOException("SQLite snapshot exceeds the database byte limit.");
                await CopyDatabasePagesAsync(input, output, size, token, io);
                using var journal = output.CreateCommand(); journal.CommandText = "PRAGMA journal_mode=DELETE"; journal.ExecuteScalar();
            }
            PrivateFile(database);
            var assets = new List<CliBackupAsset> { await DescribeAsync(stage, "configcli.db", token) };
            var copiedBytes = assets[0].Bytes;
            foreach (var relative in inputs.Where(path => path != "configcli.db"))
            {
                token.ThrowIfCancellationRequested();
                await CopyAsync(source, stage, relative, token, MaximumTotalBytes - copiedBytes, io);
                assets.Add(await DescribeAsync(stage, relative, token));
                copiedBytes += assets[^1].Bytes;
            }
            Bounds(assets);
            var manifest = new CliBackupManifest(1, "Automaton.Cli.Profile", DateTimeOffset.UtcNow, assets);
            await WriteManifestAsync(Path.Combine(stage, ManifestName), manifest, token, io);
            await VerifyAsync(stage, token);
            token.ThrowIfCancellationRequested();
            CheckAncestors(stage); CheckAncestors(destination);
            io.Publish(stage, destination);
            return Result(destination, manifest);
        }
        finally { DeleteStage(stage, destination); }
    }

    internal static Task<CliBackupResult> RestoreAsync(string backup, string destination, CancellationToken token)
        => RestoreAsync(backup, destination, token, CliProfileBackupIo.Default);

    internal static async Task<CliBackupResult> RestoreAsync(string backup, string destination, CancellationToken token, CliProfileBackupIo io)
    {
        token.ThrowIfCancellationRequested();
        backup = Absolute(backup); destination = Absolute(destination); Separate(backup, destination);
        CheckAncestors(backup); CheckAncestors(destination);
        var manifest = await VerifyManifestAsync(backup, token);
        var stage = PrepareDestination(destination);
        try
        {
            foreach (var asset in manifest.Assets) await CopyAsync(backup, stage, asset.Path, token, asset.Bytes, io);
            // Recheck staged bytes, so source mutation between verification and
            // copying cannot become a successful restore.
            foreach (var asset in manifest.Assets)
            {
                var actual = await DescribeAsync(stage, asset.Path, token);
                if (actual.Bytes != asset.Bytes || !actual.Sha256.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase)) throw new IOException("Backup changed during restore; no profile was activated.");
            }
            token.ThrowIfCancellationRequested();
            CheckDatabase(Path.Combine(stage, "configcli.db"));
            token.ThrowIfCancellationRequested();
            CheckAncestors(stage); CheckAncestors(destination);
            io.Publish(stage, destination);
            return Result(destination, manifest);
        }
        finally { DeleteStage(stage, destination); }
    }

    internal static async Task<CliBackupResult> VerifyAsync(string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        directory = Absolute(directory); CheckAncestors(directory);
        return Result(directory, await VerifyManifestAsync(directory, token));
    }

    private static async Task<CliBackupManifest> VerifyManifestAsync(string directory, CancellationToken token)
    {
        var files = TreeFiles(directory, token);
        var path = Path.Combine(directory, ManifestName);
        if (new FileInfo(path).Length > 16 * 1024 * 1024) throw new IOException("Backup manifest exceeds 16 MiB.");
        var manifest = JsonSerializer.Deserialize<CliBackupManifest>(await File.ReadAllTextAsync(path, token), Json)
            ?? throw new IOException("Backup manifest is missing.");
        if (manifest.Version != 1 || manifest.Product != "Automaton.Cli.Profile" || manifest.Assets == null) throw new IOException("Unsupported CLI profile backup.");
        Bounds(manifest.Assets);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in manifest.Assets)
        {
            token.ThrowIfCancellationRequested();
            if (asset == null || !Allowed(asset.Path) || !paths.Add(asset.Path) || asset.Sha256 == null || asset.Sha256.Length != 64 || asset.Sha256.Any(c => !Uri.IsHexDigit(c))) throw new IOException("Invalid or duplicate backup asset.");
            if (new FileInfo(Path.Combine(directory, asset.Path)).Length != asset.Bytes) throw new IOException("Backup asset size check failed: " + asset.Path);
            var actual = await DescribeAsync(directory, asset.Path, token);
            if (actual.Bytes != asset.Bytes || !actual.Sha256.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase)) throw new IOException("Backup asset integrity check failed: " + asset.Path);
        }
        if (!paths.Contains("configcli.db")) throw new IOException("Backup has no CLI database.");
        if (files.Count != paths.Count + 1 || files.Any(file => Path.GetRelativePath(directory, file).Replace('\\', '/') != ManifestName && !paths.Contains(Path.GetRelativePath(directory, file).Replace('\\', '/')))) throw new IOException("Backup contains unlisted files.");
        token.ThrowIfCancellationRequested();
        CheckDatabase(Path.Combine(directory, "configcli.db"));
        token.ThrowIfCancellationRequested();
        return manifest;
    }

    private static List<string> Inputs(string source, CancellationToken token)
    {
        var result = new List<string> { "configcli.db" };
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" }) CheckAncestors(Path.Combine(source, "configcli.db" + suffix));
        if (File.Exists(Path.Combine(source, "master-cert.pfx"))) result.Add("master-cert.pfx");
        foreach (var path in result) CheckAncestors(Path.Combine(source, path));
        var attachments = Path.Combine(source, "attachments");
        if (Directory.Exists(attachments))
        {
            foreach (var file in TreeFiles(attachments, token))
            {
                var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
                if (!Allowed(relative) || result.Count >= MaximumFiles) throw new IOException("Unsupported attachment path or too many backup files.");
                result.Add(relative);
            }
        }
        Bounds(result.Select(path => new CliBackupAsset(path, new FileInfo(Path.Combine(source, path)).Length, "")).ToArray());
        return result;
    }

    private static bool Allowed(string? path) => path is "configcli.db" or "master-cert.pfx" || path != null && AttachmentPath().IsMatch(path) && Path.GetFileName(path) is not ("." or "..");
    private static void Bounds(IReadOnlyList<CliBackupAsset> assets)
    {
        if (assets.Count > MaximumFiles) throw new IOException("Too many files in profile backup.");
        long total = 0;
        foreach (var asset in assets)
        {
            if (asset == null || asset.Bytes < 0 || asset.Bytes > MaximumFileBytes || asset.Bytes > MaximumTotalBytes - total) throw new IOException("Profile backup exceeds its file/total byte limits.");
            total += asset.Bytes;
        }
    }
    private static string Absolute(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Profile and backup directories must be absolute paths.");
        var absolute = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (absolute == Path.TrimEndingDirectorySeparator(Path.GetPathRoot(absolute)!)) throw new ArgumentException("Choose a dedicated profile or backup directory, not a filesystem root.");
        return absolute;
    }
    private static void Separate(string first, string second)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (first.Equals(second, comparison) || first.StartsWith(second + Path.DirectorySeparatorChar, comparison) || second.StartsWith(first + Path.DirectorySeparatorChar, comparison)) throw new ArgumentException("Source and destination directories must be separate and not nested.");
    }
    private static void CheckAncestors(string path)
    {
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Profile backups cannot traverse reparse points.");
    }
    private static List<string> TreeFiles(string directory, CancellationToken token)
    {
        CheckAncestors(directory);
        var pending = new Stack<string>(); pending.Push(directory); var entries = 0; var files = new List<string>();
        while (pending.TryPop(out var next))
        {
            token.ThrowIfCancellationRequested();
            foreach (var entry in Directory.EnumerateFileSystemEntries(next))
            {
                token.ThrowIfCancellationRequested();
                if (++entries > MaximumFiles + 2) throw new IOException("Profile backup has too many filesystem entries.");
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Profile backup contains a reparse entry.");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                else files.Add(entry);
            }
        }
        return files;
    }
    private static string PrepareDestination(string destination)
    {
        if (Directory.Exists(destination) || File.Exists(destination)) throw new ArgumentException("Destination must not already exist. Restore into a new profile directory.");
        var parent = Path.GetDirectoryName(destination) ?? throw new ArgumentException("Choose a dedicated destination directory.");
        Directory.CreateDirectory(parent);
        var stage = Path.Combine(parent, ".automaton-cli-backup-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(stage);
        else Directory.CreateDirectory(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return stage;
    }
    private static async Task CopyAsync(string source, string target, string relative, CancellationToken token, long remaining, CliProfileBackupIo io)
    {
        CheckAncestors(Path.Combine(source, relative));
        var outputPath = Path.Combine(target, relative); Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        await using var input = new FileStream(Path.Combine(source, relative), FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        var limit = Math.Min(MaximumFileBytes, remaining);
        if (input.Length > limit) throw new IOException("Backup file exceeds byte limit.");
        await using var output = io.CreateFile(outputPath);
        var buffer = new byte[65536]; long copied = 0; int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            if (read > limit - copied) throw new IOException("Backup file grew past its byte limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), token); copied += read;
        }
        await output.FlushAsync(token); output.Flush(true); PrivateFile(outputPath);
    }
    private static async Task WriteManifestAsync(string path, CliBackupManifest manifest, CancellationToken token, CliProfileBackupIo io)
    {
        await using var output = io.CreateFile(path);
        await output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, Json)), token);
        // The completion marker must reach the same durable-write boundary as
        // attachments before a verified stage can be published as a backup.
        await output.FlushAsync(token); output.Flush(true); PrivateFile(path);
    }
    private static async Task CopyDatabasePagesAsync(SqliteConnection input, SqliteConnection output, long pageSize, CancellationToken token, CliProfileBackupIo io)
    {
        // Use the same native backup API as BackupDatabase, but copy a bounded
        // number of pages so Ctrl+C can be observed during a large snapshot.
        using var backup = SQLitePCL.raw.sqlite3_backup_init(output.Handle, "main", input.Handle, "main");
        if (backup.IsInvalid) throw SnapshotError("Could not initialize the CLI database snapshot.", SQLitePCL.raw.sqlite3_errcode(output.Handle));
        var busyTime = TimeSpan.Zero;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var stepStart = Stopwatch.GetTimestamp();
            var result = io.StepDatabaseBackup(backup, 128);
            token.ThrowIfCancellationRequested();
            if (SQLitePCL.raw.sqlite3_backup_pagecount(backup) > MaximumFileBytes / pageSize)
                throw new IOException("SQLite snapshot grew past the database byte limit.");
            if (result == SQLitePCL.raw.SQLITE_DONE) return;
            if (result == SQLitePCL.raw.SQLITE_OK) { await Task.Yield(); continue; }
            if ((result & 0xff) is SQLitePCL.raw.SQLITE_BUSY or SQLitePCL.raw.SQLITE_LOCKED)
            {
                busyTime += Stopwatch.GetElapsedTime(stepStart);
                if (busyTime >= TimeSpan.FromSeconds(5)) throw SnapshotError("The database remained busy during the CLI snapshot; no backup was published.", result);
                var start = Stopwatch.GetTimestamp();
                await Task.Delay(25, token).ConfigureAwait(false);
                busyTime += Stopwatch.GetElapsedTime(start);
                continue;
            }
            throw SnapshotError($"SQLite snapshot page copy failed (SQLite {result}); no backup was published.", result);
        }
    }
    private static SqliteException SnapshotError(string message, int result) => new(message, result & 0xff, result);
    private static async Task<CliBackupAsset> DescribeAsync(string directory, string relative, CancellationToken token)
    {
        CheckAncestors(Path.Combine(directory, relative));
        await using var stream = new FileStream(Path.Combine(directory, relative), FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        if (stream.Length > MaximumFileBytes) throw new IOException("Backup file exceeds byte limit.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536]; long length = 0; int read;
        while ((read = await stream.ReadAsync(buffer, token)) != 0)
        {
            if (read > MaximumFileBytes - length) throw new IOException("Backup file grew past its byte limit.");
            hash.AppendData(buffer, 0, read); length += read;
        }
        return new(relative, length, Convert.ToHexString(hash.GetHashAndReset()));
    }
    private static SqliteConnection Connection(string path, SqliteOpenMode mode) => new(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 5 }.ToString());
    private static void CheckDatabase(string path)
    {
        // Snapshots are standalone, frozen files. Immutable read-only URI mode
        // prevents integrity verification from creating WAL/SHM sidecars.
        var uri = new Uri(Path.GetFullPath(path)).AbsoluteUri + "?immutable=1";
        using var connection = Connection(uri, SqliteOpenMode.ReadOnly); connection.Open();
        using var command = connection.CreateCommand(); command.CommandText = "PRAGMA quick_check";
        if (!Equals(command.ExecuteScalar(), "ok")) throw new IOException("Backup SQLite integrity check failed.");
    }
    private static void PrivateFile(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
    private static void DeleteStage(string stage, string destination)
    {
        var parent = Path.GetDirectoryName(destination)!;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!Path.GetDirectoryName(Path.GetFullPath(stage))!.Equals(parent, comparison) || !Path.GetFileName(stage).StartsWith(".automaton-cli-backup-", StringComparison.Ordinal)) throw new IOException("Refusing cleanup outside the owned staging directory.");
        if (Directory.Exists(stage)) { CheckAncestors(stage); Directory.Delete(stage, true); }
    }
    private static CliBackupResult Result(string path, CliBackupManifest manifest) => new(path, manifest.Assets.Count, manifest.Assets.Sum(asset => asset.Bytes));
}
