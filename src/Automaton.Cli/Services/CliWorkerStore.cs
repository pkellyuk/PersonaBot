using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

/// <summary>CLI-only restart catalogue; it never executes work or delivers a report.</summary>
internal sealed class CliWorkerStore
{
    internal const int MaximumPayloadBytes = 512 * 1024, MaximumRetainedBytes = 16 * 1024 * 1024;
    private static readonly ConditionalWeakTable<ConfigDatabase, object> Gates = new();
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly ConfigDatabase _database;
    private readonly object _gate;
    internal string? Notice { get; private set; }
    internal CliWorkerStore(ConfigDatabase database)
    {
        _database = database; _gate = Gates.GetValue(database, _ => new());
        database.Execute("""
            CREATE TABLE IF NOT EXISTS CliWorkerJobs(
                Id TEXT PRIMARY KEY, OwnerState TEXT NOT NULL, OwnerProject TEXT NOT NULL,
                Snapshot TEXT NOT NULL, PayloadBytes INTEGER NOT NULL);
            """);
    }

    internal IReadOnlyList<CliWorkerSnapshot> Load()
    {
        lock (_gate)
        {
            var usage = _database.Query("SELECT COUNT(*) AS Count,COALESCE(SUM(LENGTH(CAST(Snapshot AS BLOB))),0) AS Bytes FROM CliWorkerJobs").Single();
            if (Convert.ToInt64(usage["Bytes"]) > MaximumRetainedBytes)
            {
                Notice = "Saved worker catalogue exceeds 16 MiB. Records were preserved without loading their payloads. New workers are disabled until repair/restore.";
                return [];
            }
            var rows = _database.Query("""
                SELECT Id,OwnerState,OwnerProject,
                    CASE WHEN LENGTH(CAST(Snapshot AS BLOB))<=524288 THEN Snapshot ELSE NULL END AS Snapshot,
                    LENGTH(CAST(Snapshot AS BLOB)) AS ActualBytes
                FROM CliWorkerJobs ORDER BY Id LIMIT 257
                """);
            var jobs = new List<CliWorkerSnapshot>(); var changed = new List<CliWorkerSnapshot>(); var retained = 0L;
            if (rows.Count > CliWorkers.MaximumRecords) Notice = "Saved worker catalogue exceeds 256 records. New workers are disabled; saved records were preserved for repair.";
            foreach (var row in rows.Take(CliWorkers.MaximumRecords))
            {
                try
                {
                    retained += Convert.ToInt64(row["ActualBytes"]);
                    if (retained > MaximumRetainedBytes) throw new InvalidDataException("Retained catalogue allowance exceeded.");
                    var snapshot = JsonSerializer.Deserialize<CliWorkerSnapshot>(row["Snapshot"] as string ?? throw new InvalidDataException("Worker record is oversized."), Json)
                        ?? throw new InvalidDataException("Worker record is empty.");
                    Validate(snapshot);
                    if (snapshot.Id != row["Id"] as string || CanonicalState(snapshot.Owner) != row["OwnerState"] as string || CanonicalProject(snapshot.Owner) != row["OwnerProject"] as string)
                        throw new InvalidDataException("Worker ownership does not match its saved row.");
                    var recovered = snapshot with { Recovered = true };
                    if (snapshot.IsRunning)
                        recovered = recovered with { Status = CliWorkerStatus.Stopped, Activity = "Interrupted by CLI restart", FinishedAt = DateTimeOffset.UtcNow,
                            Summary = snapshot.Status == CliWorkerStatus.Starting ? "The CLI restarted during worker admission. Execution was not admitted; its saved seed may be incomplete."
                                : "The CLI restarted before this worker finished. Tool outcomes may be unknown. Inspect its saved history and workspace before deciding what to do next. No work was replayed.",
                            ReportRequired = snapshot.Status == CliWorkerStatus.Running, Reported = false };
                    if (recovered.ReportRequired && !recovered.Reported && !recovered.Reviewed)
                        recovered = recovered with { ReportError = "Restored after CLI restart. Report delivery requires an explicit retry; worker execution will not be replayed." };
                    jobs.Add(recovered);
                    if (recovered != snapshot) changed.Add(recovered);
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or OverflowException or InvalidCastException)
                { Notice = "Some saved worker records failed validation or exceeded their allowance. Their data was preserved. New workers are disabled until the catalogue is repaired/restored."; }
            }
            // Persist recovery boundaries before publishing them. Damaged data is
            // preserved; valid rows remain visible even when repair is needed.
            if (Notice == null && changed.Count != 0)
            {
                try { _database.ExecuteInTransaction((_, _) => { foreach (var job in changed) SaveCore(job, insert: false); }); }
                catch (Exception ex) when (ex is IOException or SqliteException or InvalidOperationException)
                { Notice = "Recovered worker state could not be saved. Records remain visible; new workers are disabled. Inspect the CLI database before restarting work."; }
            }
            return jobs;
        }
    }

    internal void Save(CliWorkerSnapshot snapshot, bool insert = false)
    {
        lock (_gate)
        {
            if (Notice != null) throw new InvalidOperationException(Notice);
            _database.ExecuteInTransaction((_, _) => SaveCore(snapshot, insert));
        }
    }
    private void SaveCore(CliWorkerSnapshot snapshot, bool insert)
    {
        Validate(snapshot);
        var payload = JsonSerializer.Serialize(snapshot, Json); var bytes = Encoding.UTF8.GetByteCount(payload);
        if (bytes > MaximumPayloadBytes) throw new IOException("Saved worker record exceeds 512 KiB.");
        var previous = _database.Query("SELECT OwnerState,OwnerProject,LENGTH(CAST(Snapshot AS BLOB)) AS Bytes FROM CliWorkerJobs WHERE Id=@id", new SqliteParameter("@id", snapshot.Id)).SingleOrDefault();
        if (insert && previous != null || !insert && previous == null) throw new InvalidOperationException("The saved worker identity changed.");
        if (previous != null && (previous["OwnerState"] as string != CanonicalState(snapshot.Owner) || previous["OwnerProject"] as string != CanonicalProject(snapshot.Owner)))
            throw new InvalidOperationException("The saved worker owner changed.");
        var usage = _database.Query("SELECT COUNT(*) AS Count,COALESCE(SUM(LENGTH(CAST(Snapshot AS BLOB))),0) AS Bytes FROM CliWorkerJobs").Single();
        if (insert && Convert.ToInt64(usage["Count"]) >= CliWorkers.MaximumRecords) throw new InvalidOperationException("Clear finished worker records before starting more.");
        if (Convert.ToInt64(usage["Bytes"]) - (previous == null ? 0 : Convert.ToInt64(previous["Bytes"])) + bytes > MaximumRetainedBytes)
            throw new IOException("Saved worker catalogue exceeds 16 MiB. Clear finished records before starting more.");
        if (insert)
            _database.Execute("INSERT INTO CliWorkerJobs(Id,OwnerState,OwnerProject,Snapshot,PayloadBytes) VALUES(@id,@state,@project,@payload,@bytes)",
                new SqliteParameter("@id", snapshot.Id), new SqliteParameter("@state", CanonicalState(snapshot.Owner)), new SqliteParameter("@project", CanonicalProject(snapshot.Owner)), new SqliteParameter("@payload", payload), new SqliteParameter("@bytes", bytes));
        else
            _database.Execute("UPDATE CliWorkerJobs SET Snapshot=@payload,PayloadBytes=@bytes WHERE Id=@id", new SqliteParameter("@id", snapshot.Id), new SqliteParameter("@payload", payload), new SqliteParameter("@bytes", bytes));
    }

    internal void Remove(CliWorkerOwner owner, IReadOnlyList<string> ids)
    {
        lock (_gate) _database.ExecuteInTransaction((_, _) =>
        {
            foreach (var id in ids)
            {
                var row = _database.Query("SELECT OwnerState,OwnerProject FROM CliWorkerJobs WHERE Id=@id", new SqliteParameter("@id", id)).SingleOrDefault();
                if (row == null || row["OwnerState"] as string != CanonicalState(owner) || row["OwnerProject"] as string != CanonicalProject(owner))
                    throw new InvalidOperationException("A saved worker changed owner or was removed. Refresh before clearing records.");
                _database.Execute("DELETE FROM CliWorkerJobs WHERE Id=@id", new SqliteParameter("@id", id));
            }
        });
    }
    private static string CanonicalState(CliWorkerOwner owner) => owner.StateId.Replace('\\', '/').ToUpperInvariant();
    private static string CanonicalProject(CliWorkerOwner owner) => (owner.ProjectId ?? "").ToUpperInvariant();
    private static void Validate(CliWorkerSnapshot snapshot)
    {
        static bool Text(string? value, int max, bool required = true, bool controls = false) => value == null ? !required :
            value.Length <= max && (!required || !string.IsNullOrWhiteSpace(value)) && (controls || !value.Any(char.IsControl));
        if (!Guid.TryParseExact(snapshot.Id, "N", out _) || snapshot.StateId != "workers/" + snapshot.Id || snapshot.Owner == null ||
            !Text(snapshot.Owner.StateId, 1024) || !Text(snapshot.Owner.ProjectId, 256, false) || !Text(snapshot.Title, 128) || !Text(snapshot.Brief, CliWorkers.MaximumBriefCharacters, controls: true) ||
            !Text(snapshot.Activity, 512, controls: true) || !Text(snapshot.Summary, CliWorkers.MaximumSummaryCharacters, false, true) || !Text(snapshot.ReportError, 1024, false, true) ||
            !Text(snapshot.Directory, 32768) || !Path.IsPathFullyQualified(snapshot.Directory) || !Text(snapshot.Provider, 256) || !Text(snapshot.Model, 1024) ||
            !Enum.IsDefined(snapshot.Status) || snapshot.StartedAt == default || snapshot.IsRunning && (snapshot.FinishedAt != null || snapshot.Reported) ||
            snapshot.Reviewed && (!snapshot.Recovered || snapshot.IsRunning || snapshot.Reported) ||
            !snapshot.IsRunning && snapshot.FinishedAt == null)
            throw new InvalidDataException("Saved worker metadata is invalid.");
    }
}
