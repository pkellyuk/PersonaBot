using System.Text.Json.Nodes;
using Automaton.Cli.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed partial class ProfileBackupTests : IDisposable
{
    private readonly string _root = Path.Combine(CliTestEnvironment.HomeDirectory, "backup-tests", Guid.NewGuid().ToString("N"));
    private string Source => Path.Combine(_root, "source");
    private string Backup => Path.Combine(_root, "backup");
    private string Restored => Path.Combine(_root, "restored");
    private SqliteConnection Database(bool wal = false)
    {
        Directory.CreateDirectory(Source);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(Source, "configcli.db"), Pooling = false }.ToString()); connection.Open();
        using var command = connection.CreateCommand(); command.CommandText = (wal ? "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;" : "") + "CREATE TABLE fixture(Value TEXT); INSERT INTO fixture VALUES('saved chat α');"; command.ExecuteNonQuery();
        return connection;
    }
    private static string SavedValue(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(path, "configcli.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); connection.Open();
        using var command = connection.CreateCommand(); command.CommandText = "SELECT Value FROM fixture"; return (string)command.ExecuteScalar()!;
    }
    [Fact]
    public async Task Round_trip_includes_durable_cli_data_and_excludes_desktop_and_disposable_data()
    {
        using (Database()) { }
        Directory.CreateDirectory(Path.Combine(Source, "attachments")); await File.WriteAllTextAsync(Path.Combine(Source, "attachments", "image-id"), "image fixture");
        await File.WriteAllTextAsync(Path.Combine(Source, "master-cert.pfx"), "private key fixture");
        await File.WriteAllTextAsync(Path.Combine(Source, "config.db"), "desktop must remain untouched");
        await File.WriteAllTextAsync(Path.Combine(Source, "configcli.search.db"), "derived index");
        await File.WriteAllTextAsync(Path.Combine(Source, "config.json"), "legacy config not imported");
        var original = await File.ReadAllBytesAsync(Path.Combine(Source, "configcli.db"));
        var result = await CliProfileBackup.BackupAsync(Source, Backup, default); Assert.Equal(3, result.Files);
        Assert.Equal(result, await CliProfileBackup.VerifyAsync(Backup, default));
        Assert.False(File.Exists(Path.Combine(Backup, "config.db"))); Assert.False(File.Exists(Path.Combine(Backup, "configcli.search.db")));
        Assert.False(File.Exists(Path.Combine(Backup, "config.json"))); Assert.False(File.Exists(Path.Combine(Backup, CliProfileSession.LockFileName)));
        await CliProfileBackup.RestoreAsync(Backup, Restored, default);
        Assert.Equal("saved chat α", SavedValue(Restored)); Assert.Equal("image fixture", await File.ReadAllTextAsync(Path.Combine(Restored, "attachments", "image-id")));
        Assert.Equal("private key fixture", await File.ReadAllTextAsync(Path.Combine(Restored, "master-cert.pfx")));
        Assert.False(File.Exists(Path.Combine(Restored, CliProfileBackup.ManifestName))); Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(Source, "configcli.db")));
        Assert.Equal("desktop must remain untouched", await File.ReadAllTextAsync(Path.Combine(Source, "config.db")));
    }
    [Fact]
    public async Task Snapshot_includes_committed_uncheckpointed_WAL_without_carrying_sidecars()
    {
        using var writer = Database(wal: true);
        using (var bulk = writer.CreateCommand()) { bulk.CommandText = "CREATE TABLE bulk(Payload BLOB); INSERT INTO bulk VALUES(zeroblob(2097152));"; bulk.ExecuteNonQuery(); }
        Assert.True(new FileInfo(Path.Combine(Source, "configcli.db-wal")).Length > 0);
        using var transaction = writer.BeginTransaction();
        using var update = writer.CreateCommand(); update.Transaction = transaction; update.CommandText = "UPDATE fixture SET Value='uncommitted'"; update.ExecuteNonQuery();
        await CliProfileBackup.BackupAsync(Source, Backup, default);
        Assert.Equal("saved chat α", SavedValue(Backup));
        Assert.False(File.Exists(Path.Combine(Backup, "configcli.db-wal"))); Assert.False(File.Exists(Path.Combine(Backup, "configcli.db-shm")));
        await CliProfileBackup.RestoreAsync(Backup, Restored, default); Assert.Equal("saved chat α", SavedValue(Restored));
    }
    [Fact]
    public async Task Active_profile_owner_blocks_backup_before_any_destination_exists()
    {
        using (Database()) { }
        using var lease = CliProfileSession.Acquire(Source);
        await Assert.ThrowsAsync<CliProfileInUseException>(() => CliProfileBackup.BackupAsync(Source, Backup, default)); Assert.False(Directory.Exists(Backup));
    }
    [Theory]
    [InlineData("existing")]
    [InlineData("nested")]
    [InlineData("relative")]
    public async Task Unsafe_backup_destinations_do_not_replace_source_or_existing_data(string kind)
    {
        using (Database()) { }
        Directory.CreateDirectory(Backup); await File.WriteAllTextAsync(Path.Combine(Backup, "personal"), "preserve");
        var target = kind switch { "existing" => Backup, "nested" => Path.Combine(Source, "backup"), _ => "relative-backup" };
        await Assert.ThrowsAsync<ArgumentException>(() => CliProfileBackup.BackupAsync(Source, target, default));
        Assert.Equal("saved chat α", SavedValue(Source)); Assert.Equal("preserve", await File.ReadAllTextAsync(Path.Combine(Backup, "personal")));
    }
    [Fact]
    public async Task Restore_refuses_even_an_empty_existing_profile()
    {
        using (Database()) { } await CliProfileBackup.BackupAsync(Source, Backup, default);
        Directory.CreateDirectory(Restored);
        await Assert.ThrowsAsync<ArgumentException>(() => CliProfileBackup.RestoreAsync(Backup, Restored, default)); Assert.Empty(Directory.EnumerateFileSystemEntries(Restored));
    }
    [Theory]
    [InlineData("hash")]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("traversal")]
    [InlineData("duplicate")]
    [InlineData("negative")]
    [InlineData("huge")]
    [InlineData("version")]
    public async Task Invalid_backup_refuses_verification_and_restore_without_activating_a_profile(string kind)
    {
        using (Database()) { } await CliProfileBackup.BackupAsync(Source, Backup, default);
        var path = Path.Combine(Backup, CliProfileBackup.ManifestName); var manifest = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        switch (kind)
        {
            case "hash":
                var bytes = await File.ReadAllBytesAsync(Path.Combine(Backup, "configcli.db")); bytes[^1] ^= 1;
                await File.WriteAllBytesAsync(Path.Combine(Backup, "configcli.db"), bytes); break;
            case "extra": await File.WriteAllTextAsync(Path.Combine(Backup, "personal"), "preserve"); break;
            case "missing": File.Delete(Path.Combine(Backup, "configcli.db")); break;
            case "traversal": manifest["assets"]![0]!["path"] = "../configcli.db"; break;
            case "duplicate": manifest["assets"]!.AsArray().Add(manifest["assets"]![0]!.DeepClone()); break;
            case "negative": manifest["assets"]![0]!["bytes"] = -1; break;
            case "huge": manifest["assets"]![0]!["bytes"] = CliProfileBackup.MaximumFileBytes + 1; break;
            case "version": manifest["version"] = 99; break;
        }
        await File.WriteAllTextAsync(path, manifest.ToJsonString());
        await Assert.ThrowsAnyAsync<Exception>(() => CliProfileBackup.VerifyAsync(Backup, default));
        await Assert.ThrowsAnyAsync<Exception>(() => CliProfileBackup.RestoreAsync(Backup, Restored, default));
        Assert.False(Directory.Exists(Restored)); Assert.Equal("saved chat α", SavedValue(Source));
    }
    [Fact]
    public async Task Precancelled_backup_leaves_no_published_or_staged_directory()
    {
        using (Database()) { } using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CliProfileBackup.BackupAsync(Source, Backup, cancellation.Token));
        Assert.False(Directory.Exists(Backup)); Assert.Empty(Directory.GetDirectories(_root, ".automaton-cli-backup-*"));
        using var releasedLease = CliProfileSession.Acquire(Source);
    }
    [Fact]
    public async Task Hash_case_and_escaped_directory_names_are_portable_and_verification_creates_no_sidecars()
    {
        using (Database()) { } var backup = Path.Combine(_root, "snapshot # α");
        await CliProfileBackup.BackupAsync(Source, backup, default);
        var manifestPath = Path.Combine(backup, CliProfileBackup.ManifestName); var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
        foreach (var asset in manifest["assets"]!.AsArray()) asset!["sha256"] = asset["sha256"]!.GetValue<string>().ToLowerInvariant();
        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
        var files = Directory.GetFiles(backup).Order().ToArray();
        await CliProfileBackup.VerifyAsync(backup, default); await CliProfileBackup.RestoreAsync(backup, Restored, default);
        Assert.Equal(files, Directory.GetFiles(backup).Order().ToArray()); Assert.Equal("saved chat α", SavedValue(Restored));
    }
    [Fact]
    public async Task Corrupt_database_is_preserved_and_no_backup_is_published()
    {
        Directory.CreateDirectory(Source); await File.WriteAllTextAsync(Path.Combine(Source, "configcli.db"), "not SQLite");
        await Assert.ThrowsAnyAsync<Exception>(() => CliProfileBackup.BackupAsync(Source, Backup, default));
        Assert.False(Directory.Exists(Backup)); Assert.Equal("not SQLite", await File.ReadAllTextAsync(Path.Combine(Source, "configcli.db")));
        Assert.Empty(Directory.GetDirectories(_root, ".automaton-cli-backup-*"));
    }
    [Theory]
    [InlineData("backup")]
    [InlineData("verify")]
    [InlineData("restore")]
    public void Parser_routes_profile_commands_without_starting_chat(string action)
    {
        var args = action == "restore" ? new[] { "profile", action, Backup, "--to", Restored, "--format", "json" } : ["profile", action, Backup, "--format", "json"];
        var command = CliCommandLine.Parse(args); Assert.Equal("profile", command.Command); Assert.Equal(action, command.Profile!.Action); Assert.Equal("json", command.Format);
    }
    [Theory]
    [InlineData("profile")]
    [InlineData("profile", "delete", "path")]
    [InlineData("profile", "restore", "path")]
    [InlineData("profile", "backup", "path", "--to", "other")]
    [InlineData("profile", "verify", "path", "--format", "xml")]
    [InlineData("profile", "verify", "path", "--format", "json", "--format", "json")]
    public void Invalid_profile_commands_are_rejected(params string[] args) => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
