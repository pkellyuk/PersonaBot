namespace Automaton.Cli.Services;

internal sealed record CliWorkerReceiptPage(IReadOnlyList<CliWorkerReportReceipt> Items, bool HasMore);

internal sealed partial class CliWorkerReports
{
    internal const int ReceiptPageSize = 50;
    private void InitializeReceiptArchive()
    {
        // Compact durable deduplication evidence is never expired automatically.
        // Archive reads are indexed/paged; live queue and payload quotas stay bounded.
        _database.Execute("""
            CREATE TABLE IF NOT EXISTS CliWorkerReportReceipts (
                Id TEXT PRIMARY KEY CHECK(length(Id)=32 AND Id NOT GLOB '*[^0-9a-fA-F]*'),
                StateId TEXT NOT NULL, ProjectId TEXT, PayloadHash TEXT NOT NULL
                    CHECK(length(PayloadHash)=64 AND PayloadHash NOT GLOB '*[^0-9A-F]*'),
                Status INTEGER NOT NULL CHECK(Status IN (2,5)), CreatedAt TEXT NOT NULL)
            """);
        _database.Execute("CREATE INDEX IF NOT EXISTS IX_CliWorkerReportReceipts_OwnerPage ON CliWorkerReportReceipts(StateId,COALESCE(ProjectId,''),CreatedAt,Id)");
    }

    internal int ArchiveAcknowledged(CliWorkerOwner owner, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(owner); var count = 0;
        lock (_writeGate) _database.ExecuteInTransaction((_, _) => count = ArchiveAcknowledgedCore(owner, _maximumRecords, token));
        return count;
    }

    // Caller owns the per-database writer gate and transaction. A failed archive
    // or failed incoming admission rolls back both the copy and the deletion.
    private int ArchiveAcknowledgedCore(CliWorkerOwner? owner, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var rows = _database.Query("""
            SELECT Id,StateId,ProjectId,PayloadHash,Status,CreatedAt FROM CliWorkerReports
            WHERE Status IN (2,5) AND Payload IS NULL AND PayloadBytes=0
                AND (@state IS NULL OR (StateId=@state AND COALESCE(ProjectId,'')=@project))
            ORDER BY CreatedAt,Id LIMIT @limit
            """, new("@state", (object?)owner?.StateId.Replace('\\', '/').ToUpperInvariant() ?? DBNull.Value),
            new("@project", owner?.ProjectId?.ToUpperInvariant() ?? ""), new("@limit", limit));
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            _database.Execute("""
                INSERT INTO CliWorkerReportReceipts(Id,StateId,ProjectId,PayloadHash,Status,CreatedAt)
                VALUES(@id,@state,@project,@hash,@status,@created)
                """, Id((string)row["Id"]!), new("@state", row["StateId"]!), new("@project", row["ProjectId"] ?? DBNull.Value),
                new("@hash", row["PayloadHash"]!), new("@status", row["Status"]!), new("@created", row["CreatedAt"]!));
            _database.Execute("DELETE FROM CliWorkerReports WHERE Id=@id", Id((string)row["Id"]!));
        }
        return rows.Count;
    }

    internal CliWorkerReportReceipt? FindReceipt(CliWorkerOwner owner, string id)
    {
        var row = _database.Query("SELECT Id,StateId,ProjectId,Status,Notice FROM CliWorkerReports WHERE Id=@id", Id(id)).FirstOrDefault();
        if (row != null) return Owner(row).Matches(owner) ? new(id, Owner(row), Status(row), row["Notice"] as string) : null;
        row = ArchivedRow(id);
        return row != null && Owner(row).Matches(owner) ? ArchivedReceipt(row) : null;
    }

    internal CliWorkerReceiptPage ArchivedForOwner(CliWorkerOwner owner, int offset = 0, int limit = ReceiptPageSize)
    {
        if (offset < 0 || limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit), "Use a nonnegative offset and 1–100 receipts per page.");
        var rows = _database.Query("""
            SELECT Id,StateId,ProjectId,Status FROM CliWorkerReportReceipts
            WHERE StateId=@state AND COALESCE(ProjectId,'')=@project ORDER BY CreatedAt,Id LIMIT @limit OFFSET @offset
            """, new("@state", owner.StateId.Replace('\\', '/').ToUpperInvariant()), new("@project", owner.ProjectId?.ToUpperInvariant() ?? ""),
            new("@limit", limit + 1), new("@offset", offset));
        return new(rows.Take(limit).Select(ArchivedReceipt).ToArray(), rows.Count > limit);
    }

    private Dictionary<string, object?>? ArchivedRow(string id) => _database.Query("SELECT * FROM CliWorkerReportReceipts WHERE Id=@id", Id(id)).FirstOrDefault();
    private static CliWorkerReportReceipt ArchivedReceipt(Dictionary<string, object?> row) => new((string)row["Id"]!, Owner(row), Status(row),
        "Acknowledged receipt archived. Saved chats were preserved; duplicate delivery remains blocked.", Archived: true);
}
