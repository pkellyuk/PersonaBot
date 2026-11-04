using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

internal sealed record CliRecoveryReview(CliChat Chat, string Token, long CanonicalRevision, string? Canonical,
    long BaseRevision, string Snapshot, string? ActiveToolCallId, string CapturedAt);
internal sealed record CliRecoveryResolution(string ArchiveId, string Mode, CliChat? RecoveredChat);
internal sealed record CliRecoveryArchivePage(int Offset, int Limit, bool HasMore, IReadOnlyList<Dictionary<string, object?>> Items);

internal sealed partial class CliWorkspaceService
{
    private const int RecoveryBytes = 32 * 1024 * 1024;
    internal CliRecoveryReview ReviewRecovery(CliChat expected)
    {
        CliRecoveryReview? result = null;
        _database.ExecuteInTransaction((_, _) => result = ReadRecovery(expected));
        return result!;
    }
    private CliRecoveryReview ReadRecovery(CliChat expected)
    {
        var chat = ResolveCapturedChat(expected);
        if (!HasRecoveryTable()) throw new InvalidOperationException("This chat has no interrupted checkpoint.");
        var sizes = _database.Query("SELECT length(CAST(Snapshot AS BLOB)) AS Bytes FROM CliConversationRecovery WHERE StateId=@id", new SqliteParameter("@id", chat.StateId)).SingleOrDefault();
        if (sizes == null) throw new InvalidOperationException("This chat has no interrupted checkpoint.");
        if (Convert.ToInt64(sizes["Bytes"]) > RecoveryBytes || _database.ExecuteScalar<long>("SELECT COALESCE(length(CAST(State AS BLOB)),0) FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", chat.StateId)) > RecoveryBytes) throw new IOException("Recovery payload exceeds 32 MiB; preserve the profile and use an offline database recovery procedure.");
        var row = _database.Query("SELECT * FROM CliConversationRecovery WHERE StateId=@id", new SqliteParameter("@id", chat.StateId)).Single();
        var canonical = _database.Query("SELECT * FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", chat.StateId)).SingleOrDefault();
        var revision = canonical == null ? 0 : Convert.ToInt64(canonical["Revision"]);
        var raw = canonical?["State"] as string;
        var snapshot = row["Snapshot"] as string ?? throw new IOException("Checkpoint has no text payload; preserve the profile for offline recovery.");
        var active = row["ActiveToolCallId"] as string; var at = row["CapturedAt"] as string ?? ""; var baseline = Convert.ToInt64(row["BaseRevision"]);
        static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var metadata = canonical?.Where(pair => pair.Key != "State").ToDictionary(pair => pair.Key, pair => pair.Value);
        var identity = JsonSerializer.Serialize(new { chat.StateId, chat.ThreadId, chat.ProjectId, revision, canonicalMetadata = metadata, rawHash = raw == null ? null : Digest(raw), snapshotHash = Digest(snapshot), active, at, baseline });
        return new(chat, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))), revision, raw, baseline, snapshot, active, at);
    }
    internal async Task<CliRecoveryResolution> ResolveRecoveryAsync(CliChat expected, string reviewToken, bool fork, string? name = null, CancellationToken token = default)
    {
        if (reviewToken.Length != 64 || reviewToken.Any(c => !Uri.IsHexDigit(c))) throw new ArgumentException("Supply the exact review token from chat recovery.");
        using var gate = await ConversationExecutionGate.EnterAsync(expected.StateId, token);
        CliRecoveryResolution? result = null;
        _database.ExecuteInTransaction((_, _) =>
        {
            token.ThrowIfCancellationRequested(); var review = ReadRecovery(expected);
            if (!review.Token.Equals(reviewToken, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Saved data or checkpoint changed since review. Review again before resolving it.");
            if (review.Canonical == null) throw new InvalidOperationException("No saved version exists to keep. Preserve/export this checkpoint for offline recovery.");
            CliChat? recovered = null;
            if (fork)
            {
                var state = JsonSerializer.Deserialize<ConversationState>(review.Snapshot, Json) ?? throw new IOException("Checkpoint cannot be read; it remains preserved.");
                if (state.Messages == null || state.Messages.Count > 100_000 || state.Messages.Any(message => message == null || message.Parts == null) || state.ProjectId != null && state.ProjectId != review.Chat.ProjectId) throw new IOException("Checkpoint owner/messages are invalid; it remains preserved.");
                var owner = review.Chat.ProjectId == null ? null : Projects().SingleOrDefault(project => project.Id == review.Chat.ProjectId) ?? throw new InvalidOperationException("Restore the chat's project registration before keeping a recovered copy.");
                var thread = Guid.NewGuid().ToString(); var stateId = owner == null ? "cli-recovered-" + thread : $"projects/{owner.Id}/{thread}.json";
                var title = ValidName(name ?? review.Chat.Name[..Math.Min(175, review.Chat.Name.Length)] + " - recovered");
                state.SessionId = thread; state.DisplayName = title; state.ProjectId = owner?.Id; state.Revision = 0; state.IsProcessing = false; state.FullPermissionMode = false; state.Agent = "chat";
                state.StatusText = "Recovered copy; interrupted tool outcomes may be unknown";
                CliConversationPersistence.ClosePendingTools(state.Messages, review.ActiveToolCallId);
                if (owner != null) _database.SaveThread(thread, owner.Id, title, stateId, false, DateTime.UtcNow, DateTime.UtcNow);
                if (!new ConversationPersistenceService(stateId, owner?.Id).SaveStateAsync(CliAttachmentPersistence.Durable(state)).GetAwaiter().GetResult()) throw new IOException("Recovered copy could not be saved; resolution rolled back.");
                // Preserve fields a newer compatible CLI may have journaled while
                // updating known identity, policy and interrupted-tool fields.
                var merged = MergeRecovery(JsonNode.Parse(review.Snapshot), JsonSerializer.SerializeToNode(CliAttachmentPersistence.Durable(state), Json));
                _database.Execute("UPDATE ConversationState SET State=@state WHERE Id=@id", new("@state", merged!.ToJsonString()), new("@id", stateId));
                recovered = new(stateId, title, owner == null ? null : thread, owner?.Id, owner?.Name, false);
            }
            _database.Execute("""
                CREATE TABLE IF NOT EXISTS CliRecoveryArchives (
                    Id TEXT PRIMARY KEY, StateId TEXT NOT NULL, ReviewToken TEXT NOT NULL,
                    Canonical TEXT NOT NULL, CanonicalRevision INTEGER NOT NULL, Snapshot TEXT NOT NULL,
                    BaseRevision INTEGER NOT NULL, ActiveToolCallId TEXT, CapturedAt TEXT NOT NULL,
                    ResolvedAt TEXT NOT NULL, Mode TEXT NOT NULL, ForkStateId TEXT)
                """);
            _database.Execute("CREATE INDEX IF NOT EXISTS IX_CliRecoveryArchives_State ON CliRecoveryArchives(StateId,ResolvedAt DESC,Id DESC)");
            var id = Guid.NewGuid().ToString(); var mode = fork ? "keep-both" : "keep-saved";
            _database.Execute("""
                INSERT INTO CliRecoveryArchives (Id,StateId,ReviewToken,Canonical,CanonicalRevision,Snapshot,BaseRevision,ActiveToolCallId,CapturedAt,ResolvedAt,Mode,ForkStateId)
                VALUES (@archive,@id,@token,@canonical,@revision,@snapshot,@base,@active,@captured,@resolved,@mode,@fork)
                """, new("@archive", id), new("@id", review.Chat.StateId), new("@token", review.Token), new("@canonical", review.Canonical), new("@revision", review.CanonicalRevision),
                new("@snapshot", review.Snapshot), new("@base", review.BaseRevision), new("@active", (object?)review.ActiveToolCallId ?? DBNull.Value), new("@captured", review.CapturedAt),
                new("@resolved", DateTimeOffset.UtcNow.ToString("O")), new("@mode", mode), new("@fork", (object?)recovered?.StateId ?? DBNull.Value));
            token.ThrowIfCancellationRequested();
            if (_database.Execute("DELETE FROM CliConversationRecovery WHERE StateId=@id", new SqliteParameter("@id", review.Chat.StateId)) != 1) throw new IOException("Checkpoint disappeared; resolution rolled back.");
            result = new(id, mode, recovered);
        });
        SystemEvents.RaiseProjectTreeChanged(); return result!;
    }
    private static JsonNode? MergeRecovery(JsonNode? original, JsonNode? normalized)
    {
        if (original is JsonObject oldObject && normalized is JsonObject newObject)
        {
            var result = (JsonObject)oldObject.DeepClone();
            foreach (var pair in newObject)
            {
                var oldKey = result.Select(item => item.Key).FirstOrDefault(key => key.Equals(pair.Key, StringComparison.OrdinalIgnoreCase));
                var oldValue = oldKey == null ? null : result[oldKey];
                var value = MergeRecovery(oldValue, pair.Value);
                if (oldKey != null) result.Remove(oldKey);
                result[pair.Key] = value;
            }
            return result;
        }
        if (original is JsonArray oldArray && normalized is JsonArray newArray)
        {
            var result = new JsonArray();
            for (var index = 0; index < newArray.Count; index++) result.Add(MergeRecovery(index < oldArray.Count ? oldArray[index] : null, newArray[index]));
            return result;
        }
        return normalized?.DeepClone();
    }
    internal object RecoveryArchive(CliChat expected, string? archive = null, int offset = 0, int limit = 50)
    {
        if (offset < 0 || offset > int.MaxValue - 100 || limit is < 1 or > 100) throw new ArgumentException("Use archive offset >= 0 and limit 1–100.");
        var chat = ResolveCapturedChat(expected);
        if (_database.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='CliRecoveryArchives' AND type='table'") == 0)
        { if (archive != null) throw new ArgumentException("Recovery archive was not found for this chat."); return new CliRecoveryArchivePage(offset, limit, false, []); }
        if (archive == null)
        {
            var rows = _database.Query("SELECT Id,ReviewToken,CanonicalRevision,BaseRevision,CapturedAt,ResolvedAt,Mode,ForkStateId FROM CliRecoveryArchives WHERE StateId=@id ORDER BY ResolvedAt DESC,Id DESC LIMIT @limit OFFSET @offset", new SqliteParameter("@id", chat.StateId), new("@limit", limit + 1), new("@offset", offset));
            return new CliRecoveryArchivePage(offset, limit, rows.Count > limit, rows.Take(limit).ToArray());
        }
        var bytes = _database.ExecuteScalar<long>("SELECT length(CAST(Canonical AS BLOB))+length(CAST(Snapshot AS BLOB)) FROM CliRecoveryArchives WHERE StateId=@id AND Id=@archive", new SqliteParameter("@id", chat.StateId), new("@archive", archive));
        if (bytes > 2L * RecoveryBytes) throw new IOException("Recovery archive exceeds 64 MiB; preserve the profile for offline recovery.");
        return _database.Query("SELECT * FROM CliRecoveryArchives WHERE StateId=@id AND Id=@archive", new SqliteParameter("@id", chat.StateId), new("@archive", archive)).SingleOrDefault()
            ?? throw new ArgumentException("Recovery archive was not found for this chat.");
    }
}
