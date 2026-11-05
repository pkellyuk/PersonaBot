using System.Security.Cryptography;
using Automaton.Cli.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed partial class ProfileBackupTests
{
    private async Task<byte[]> AttachmentFixture()
    {
        using (Database()) { }
        Directory.CreateDirectory(Path.Combine(Source, "attachments"));
        var bytes = new byte[131072]; new Random(17).NextBytes(bytes);
        await File.WriteAllBytesAsync(Path.Combine(Source, "attachments", "image-id"), bytes);
        return bytes;
    }

    private static Dictionary<string, string> Inventory(string directory) => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        .Where(path => Path.GetFileName(path) != CliProfileSession.LockFileName)
        .ToDictionary(path => Path.GetRelativePath(directory, path), path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));

    private static void Unchanged(Dictionary<string, string> before, string directory)
    {
        var after = Inventory(directory); Assert.Equal(before.Count, after.Count);
        foreach (var pair in before) Assert.Equal(pair.Value, after[pair.Key]);
    }

    [Theory]
    [InlineData(false, "image-id", "write")]
    [InlineData(false, CliProfileBackup.ManifestName, "write")]
    [InlineData(false, CliProfileBackup.ManifestName, "flush")]
    [InlineData(false, "image-id", "cancel")]
    [InlineData(false, "", "publish")]
    [InlineData(true, "configcli.db", "write")]
    [InlineData(true, "image-id", "write")]
    [InlineData(true, "image-id", "flush")]
    [InlineData(true, "image-id", "cancel")]
    [InlineData(true, "", "publish")]
    public async Task Copy_flush_cancellation_and_publication_faults_do_not_activate_partial_data(bool restore, string file, string fault)
    {
        var bytes = await AttachmentFixture(); var sourceBefore = Inventory(Source);
        if (restore) await CliProfileBackup.BackupAsync(Source, Backup, default);
        var input = restore ? Backup : Source; var target = restore ? Restored : Backup;
        var inputBefore = Inventory(input);
        using var cancellation = new CancellationTokenSource();
        var io = new FaultIo(file, fault, cancellation);
        var operation = restore ? CliProfileBackup.RestoreAsync(input, target, cancellation.Token, io)
            : CliProfileBackup.BackupAsync(input, target, cancellation.Token, io);
        if (fault == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        else await Assert.ThrowsAsync<IOException>(() => operation);
        Assert.True(io.FaultReached, "The requested filesystem boundary was not reached.");
        if (fault is "write" or "cancel") Assert.Equal(17, io.WrittenBeforeFailure);
        if (fault == "publish")
        {
            Assert.Equal("unrelated destination", await File.ReadAllTextAsync(Path.Combine(target, "personal.txt")));
            Assert.Single(Directory.EnumerateFiles(target));
        }
        else { Assert.False(Directory.Exists(target)); Assert.Equal(0, io.PublishCalls); }
        Assert.Empty(Directory.GetDirectories(_root, ".automaton-cli-backup-*"));
        Unchanged(sourceBefore, Source); Unchanged(inputBefore, input);
        using (CliProfileSession.Acquire(Source)) { } // Failed backup did not retain ownership.
        var retry = target + "-retry";
        if (restore) await CliProfileBackup.RestoreAsync(input, retry, default);
        else { await CliProfileBackup.BackupAsync(input, retry, default); await CliProfileBackup.VerifyAsync(retry, default); }
        Assert.Equal("saved chat α", SavedValue(retry));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(retry, "attachments", "image-id")));
    }

    [Fact]
    public async Task Backup_flushes_the_manifest_to_disk_before_publication()
    {
        await AttachmentFixture(); using var cancellation = new CancellationTokenSource();
        var io = new FaultIo("", "none", cancellation);
        await CliProfileBackup.BackupAsync(Source, Backup, default, io);
        Assert.True(io.ManifestFlushedBeforePublish); Assert.Equal(1, io.PublishCalls);
        await CliProfileBackup.VerifyAsync(Backup, default);
    }

    [Fact]
    public async Task Restore_refuses_a_backup_changed_after_validation_and_keeps_the_external_change()
    {
        var bytes = await AttachmentFixture(); var sourceBefore = Inventory(Source);
        await CliProfileBackup.BackupAsync(Source, Backup, default);
        var changed = bytes.Select(b => (byte)(b ^ 0xff)).ToArray();
        var io = new MutationIo(() => File.WriteAllBytes(Path.Combine(Backup, "attachments", "image-id"), changed));
        var failure = await Assert.ThrowsAsync<IOException>(() => CliProfileBackup.RestoreAsync(Backup, Restored, default, io));
        Assert.Contains("changed during restore", failure.Message);
        Assert.True(io.Changed); Assert.Equal(0, io.PublishCalls); Assert.False(Directory.Exists(Restored));
        Assert.Empty(Directory.GetDirectories(_root, ".automaton-cli-backup-*"));
        Assert.Equal(changed, await File.ReadAllBytesAsync(Path.Combine(Backup, "attachments", "image-id")));
        Unchanged(sourceBefore, Source);
        await Assert.ThrowsAsync<IOException>(() => CliProfileBackup.VerifyAsync(Backup, default));
    }

    private sealed class MutationIo(Action mutate) : CliProfileBackupIo
    {
        internal bool Changed; internal int PublishCalls;
        internal override FileStream CreateFile(string path)
        {
            if (!Changed) { mutate(); Changed = true; }
            return base.CreateFile(path);
        }
        internal override void Publish(string stage, string destination) { PublishCalls++; base.Publish(stage, destination); }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("full")]
    [InlineData("io-error")]
    [InlineData("io-error-extended")]
    [InlineData("busy-once")]
    [InlineData("locked-once")]
    [InlineData("busy-extended-once")]
    [InlineData("busy-timeout")]
    public async Task Incremental_database_snapshot_cancels_fails_or_retries_without_losing_source_data(string fault)
    {
        using (var source = Database())
        {
            using var bulk = source.CreateCommand(); bulk.CommandText = "CREATE TABLE bulk(Payload BLOB); INSERT INTO bulk VALUES(zeroblob(2097152));"; bulk.ExecuteNonQuery();
        }
        var before = Inventory(Source); using var cancellation = new CancellationTokenSource();
        var io = new DatabaseFaultIo(fault, cancellation);
        var operation = CliProfileBackup.BackupAsync(Source, Backup, cancellation.Token, io);
        if (fault is "busy-once" or "locked-once" or "busy-extended-once")
        {
            await operation; Assert.True(io.Calls > 2); Assert.Equal("saved chat α", SavedValue(Backup));
            await CliProfileBackup.VerifyAsync(Backup, default);
        }
        else
        {
            if (fault == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            else
            {
                var exception = await Assert.ThrowsAsync<SqliteException>(() => operation);
                Assert.Equal(fault switch { "full" => SQLitePCL.raw.SQLITE_FULL, "io-error" or "io-error-extended" => SQLitePCL.raw.SQLITE_IOERR, _ => SQLitePCL.raw.SQLITE_BUSY }, exception.SqliteErrorCode);
                if (fault == "io-error-extended") Assert.Equal(SQLitePCL.raw.SQLITE_IOERR | 3 << 8, exception.SqliteExtendedErrorCode);
            }
            Assert.True(io.Calls > 0); Assert.False(Directory.Exists(Backup)); Assert.Empty(Directory.GetDirectories(_root, ".automaton-cli-backup-*"));
            using (CliProfileSession.Acquire(Source)) { }
            await CliProfileBackup.BackupAsync(Source, Backup, default); Assert.Equal("saved chat α", SavedValue(Backup));
        }
        Unchanged(before, Source);
    }

    private sealed class DatabaseFaultIo(string fault, CancellationTokenSource cancellation) : CliProfileBackupIo
    {
        internal int Calls;
        internal override int StepDatabaseBackup(SQLitePCL.sqlite3_backup backup, int pages)
        {
            Calls++; Assert.InRange(pages, 1, 128);
            if (fault == "busy-timeout" || Calls == 1 && fault == "busy-once") return SQLitePCL.raw.SQLITE_BUSY;
            if (Calls == 1 && fault == "locked-once") return SQLitePCL.raw.SQLITE_LOCKED;
            if (Calls == 1 && fault == "busy-extended-once") return SQLitePCL.raw.SQLITE_BUSY | 1 << 8;
            var result = base.StepDatabaseBackup(backup, pages);
            if (Calls == 1)
            {
                Assert.Equal(SQLitePCL.raw.SQLITE_OK, result); // A real partial native copy, not an already completed tiny database.
                if (fault == "cancel") cancellation.Cancel();
                if (fault == "full") return SQLitePCL.raw.SQLITE_FULL;
                if (fault == "io-error") return SQLitePCL.raw.SQLITE_IOERR;
                if (fault == "io-error-extended") return SQLitePCL.raw.SQLITE_IOERR | 3 << 8;
            }
            return result;
        }
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(16384)]
    [InlineData(65536)]
    public async Task Database_snapshots_preserve_nondefault_page_sizes_and_contents(int pageSize)
    {
        Directory.CreateDirectory(Source);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(Source, "configcli.db"), Pooling = false }.ToString()))
        {
            connection.Open(); using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA page_size={pageSize}; CREATE TABLE fixture(Value TEXT); INSERT INTO fixture VALUES('saved chat α'); CREATE TABLE bulk(Payload BLOB); INSERT INTO bulk VALUES(zeroblob(2097152));";
            command.ExecuteNonQuery();
        }
        await CliProfileBackup.BackupAsync(Source, Backup, default); await CliProfileBackup.RestoreAsync(Backup, Restored, default);
        Assert.Equal("saved chat α", SavedValue(Restored));
        using var restored = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(Restored, "configcli.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        restored.Open(); using var query = restored.CreateCommand(); query.CommandText = "PRAGMA page_size"; Assert.Equal(pageSize, Convert.ToInt32(query.ExecuteScalar()));
        query.CommandText = "SELECT length(Payload) FROM bulk"; Assert.Equal(2097152, Convert.ToInt32(query.ExecuteScalar()));
    }

    [Theory]
    [InlineData("backup")]
    [InlineData("restore")]
    [InlineData("verify")]
    public async Task Precancelled_profile_operations_do_not_inspect_or_create_nonexistent_directories(string action)
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var operation = action switch
        {
            "backup" => CliProfileBackup.BackupAsync(Source, Backup, cancellation.Token),
            "restore" => CliProfileBackup.RestoreAsync(Backup, Restored, cancellation.Token),
            _ => CliProfileBackup.VerifyAsync(Backup, cancellation.Token)
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation); Assert.False(Directory.Exists(_root));
    }

    private sealed class FaultIo(string file, string fault, CancellationTokenSource cancellation) : CliProfileBackupIo
    {
        internal bool FaultReached, ManifestFlushed, ManifestFlushedBeforePublish;
        internal long WrittenBeforeFailure; internal int PublishCalls;
        internal override FileStream CreateFile(string path) => new FaultFile(path, this, Path.GetFileName(path) == file ? fault : "none", cancellation);
        internal override void Publish(string stage, string destination)
        {
            PublishCalls++; ManifestFlushedBeforePublish = ManifestFlushed;
            if (fault == "publish")
            {
                FaultReached = true;
                Directory.CreateDirectory(destination);
                File.WriteAllText(Path.Combine(destination, "personal.txt"), "unrelated destination");
            }
            base.Publish(stage, destination);
        }
        private sealed class FaultFile(string path, FaultIo owner, string failure, CancellationTokenSource cancellation)
            : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true)
        {
            private bool _failed;
            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
            {
                if (!_failed && failure is "write" or "cancel")
                {
                    _failed = true;
                    await base.WriteAsync(buffer[..Math.Min(17, buffer.Length)], token);
                    owner.WrittenBeforeFailure = Position; owner.FaultReached = true;
                    if (failure == "cancel") { cancellation.Cancel(); token.ThrowIfCancellationRequested(); }
                    throw new IOException("Injected filesystem quota refusal after a partial write.");
                }
                await base.WriteAsync(buffer, token);
            }
            public override void Flush(bool flushToDisk)
            {
                if (flushToDisk && failure == "flush") { owner.FaultReached = true; throw new IOException("Injected durable flush failure."); }
                base.Flush(flushToDisk);
                if (flushToDisk && Path.GetFileName(path) == CliProfileBackup.ManifestName) owner.ManifestFlushed = true;
            }
        }
    }
}
