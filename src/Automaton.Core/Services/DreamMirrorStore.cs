using System.Text.Json;
using Microsoft.Data.Sqlite;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// Read/write API for dream mirror conversations. Mirrors live in DreamConversationState
/// and DreamConversationMessages — same shape as ConversationState / ConversationMessages.
/// A mirror is keyed on the source conversation's SessionId, so writing a mirror for the
/// same source GUID twice updates the existing mirror.
/// </summary>
public static class DreamMirrorStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// Upserts a dream mirror keyed on <paramref name="sourceSessionId"/>. Replaces any
    /// existing mirror's messages with <paramref name="messages"/>. Raises
    /// <see cref="SystemEvents.RaiseDreamConversationSaved"/> so the FTS index picks it up.
    /// </summary>
    public static bool WriteMirror(string sourceSessionId, string title, string? projectId, IReadOnlyList<DreamMirrorMessage> messages)
    {
        if (string.IsNullOrWhiteSpace(sourceSessionId))
        {
            throw new ArgumentException("sourceSessionId is required", nameof(sourceSessionId));
        }

        if (messages == null)
        {
            throw new ArgumentNullException(nameof(messages));
        }

        AutomatonDebug.Log($"DreamMirrorStore.WriteMirror: Entry - sourceSessionId={sourceSessionId}, title={title}, projectId={projectId ?? "null"}, messageCount={messages.Count}");

        try
        {
            var db = ConfigDatabase.Instance;
            var now = DateTime.UtcNow.ToString("O");
            var coreMessages = messages.Select(m => new Message
            {
                Id = string.IsNullOrWhiteSpace(m.Id) ? Guid.NewGuid().ToString() : m.Id,
                Role = m.Role ?? "assistant",
                Content = m.Content ?? string.Empty
            }).ToList();

            var state = new ConversationState
            {
                SessionId = sourceSessionId,
                ProjectId = projectId,
                Messages = coreMessages,
                Agent = title ?? string.Empty,
                Revision = 0,
                LastSavedAt = DateTimeOffset.UtcNow,
                Version = 1
            };

            var stateJson = JsonSerializer.Serialize(state, JsonOptions);

            // Upsert the mirror state row, keyed on the source SessionId.
            // IterationCount starts at 1 on first write and increments on every refinement,
            // so the LLM can tell how many times it has curated a given source. LastDreamedAt
            // tracks the most recent touch — independent from UpdatedAt (which can be bumped
            // by other metadata changes if we add them later).
            db.Execute(@"
                INSERT INTO DreamConversationState (Id, ProjectId, ThreadId, State, SessionId, Agent, Revision, IterationCount, LastDreamedAt, CreatedAt, UpdatedAt)
                VALUES (@Id, @ProjectId, @ThreadId, @State, @SessionId, @Agent, 0, 1, @LastDreamedAt, @CreatedAt, @UpdatedAt)
                ON CONFLICT(Id) DO UPDATE SET
                    ProjectId = excluded.ProjectId,
                    State = excluded.State,
                    SessionId = excluded.SessionId,
                    Agent = excluded.Agent,
                    Revision = DreamConversationState.Revision + 1,
                    IterationCount = DreamConversationState.IterationCount + 1,
                    LastDreamedAt = excluded.LastDreamedAt,
                    UpdatedAt = excluded.UpdatedAt",
                new SqliteParameter("@Id", sourceSessionId),
                new SqliteParameter("@ProjectId", (object?)projectId ?? DBNull.Value),
                new SqliteParameter("@ThreadId", sourceSessionId),
                new SqliteParameter("@State", stateJson),
                new SqliteParameter("@SessionId", sourceSessionId),
                new SqliteParameter("@Agent", title ?? string.Empty),
                new SqliteParameter("@LastDreamedAt", now),
                new SqliteParameter("@CreatedAt", now),
                new SqliteParameter("@UpdatedAt", now));

            // Replace the mirror's messages: delete previous, insert new.
            db.Execute("DELETE FROM DreamConversationMessages WHERE StateId = @StateId",
                new SqliteParameter("@StateId", sourceSessionId));

            for (int i = 0; i < coreMessages.Count; i++)
            {
                var msg = coreMessages[i];
                db.Execute(@"
                    INSERT INTO DreamConversationMessages (Id, StateId, MessageIndex, MessageId, Role, Content, Parts, CreatedAt)
                    VALUES (@Id, @StateId, @MessageIndex, @MessageId, @Role, @Content, NULL, @CreatedAt)",
                    new SqliteParameter("@Id", Guid.NewGuid().ToString()),
                    new SqliteParameter("@StateId", sourceSessionId),
                    new SqliteParameter("@MessageIndex", i),
                    new SqliteParameter("@MessageId", msg.Id ?? Guid.NewGuid().ToString()),
                    new SqliteParameter("@Role", msg.Role),
                    new SqliteParameter("@Content", msg.Content ?? string.Empty),
                    new SqliteParameter("@CreatedAt", now));
            }

            // Notify the search service so it indexes the mirror into DreamConversationSearch.
            SystemEvents.RaiseDreamConversationSaved(state);

            AutomatonDebug.Log($"DreamMirrorStore.WriteMirror: Exit - wrote {coreMessages.Count} messages");
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DreamMirrorStore.WriteMirror: Failed - {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Reads the dream mirror keyed on the given source SessionId. Returns null if no mirror exists.
    /// </summary>
    public static DreamMirror? ReadMirror(string sourceSessionId)
    {
        if (string.IsNullOrWhiteSpace(sourceSessionId))
        {
            throw new ArgumentException("sourceSessionId is required", nameof(sourceSessionId));
        }

        AutomatonDebug.Log($"DreamMirrorStore.ReadMirror: Entry - sourceSessionId={sourceSessionId}");

        try
        {
            var db = ConfigDatabase.Instance;
            var row = db.Query(@"
                SELECT Id, ProjectId, Agent, UpdatedAt, IterationCount, LastDreamedAt
                FROM DreamConversationState
                WHERE Id = @Id OR SessionId = @Id OR Id LIKE @IdPrefix OR SessionId LIKE @IdPrefix
                LIMIT 1",
                new SqliteParameter("@Id", sourceSessionId),
                new SqliteParameter("@IdPrefix", sourceSessionId + "%"))
                .FirstOrDefault();

            if (row == null)
            {
                AutomatonDebug.Log("DreamMirrorStore.ReadMirror: Exit - mirror not found");
                return null;
            }

            var resolvedId = row["Id"] as string ?? sourceSessionId;
            var messageRows = db.Query(@"
                SELECT MessageId, Role, Content
                FROM DreamConversationMessages
                WHERE StateId = @StateId
                ORDER BY MessageIndex ASC",
                new SqliteParameter("@StateId", resolvedId));

            var messages = messageRows.Select(m => new DreamMirrorMessage
            {
                Id = m.TryGetValue("MessageId", out var id) ? id as string ?? string.Empty : string.Empty,
                Role = m.TryGetValue("Role", out var role) ? role as string ?? string.Empty : string.Empty,
                Content = m.TryGetValue("Content", out var content) ? content as string ?? string.Empty : string.Empty
            }).ToList();

            AutomatonDebug.Log($"DreamMirrorStore.ReadMirror: Exit - found mirror with {messages.Count} messages");

            return new DreamMirror
            {
                SourceSessionId = resolvedId,
                ProjectId = row.TryGetValue("ProjectId", out var pid) ? pid as string : null,
                Title = row.TryGetValue("Agent", out var agent) ? agent as string ?? string.Empty : string.Empty,
                UpdatedAt = row.TryGetValue("UpdatedAt", out var updatedRaw) ? updatedRaw as string ?? string.Empty : string.Empty,
                IterationCount = row.TryGetValue("IterationCount", out var iterRaw) && iterRaw != null ? Convert.ToInt32(iterRaw) : 0,
                LastDreamedAt = row.TryGetValue("LastDreamedAt", out var lastRaw) ? lastRaw as string ?? string.Empty : string.Empty,
                Messages = messages
            };
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DreamMirrorStore.ReadMirror: Failed - {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Lists existing dream mirrors, most recently updated first.
    /// </summary>
    public static List<DreamMirrorSummary> ListMirrors(string? projectId, int limit)
    {
        if (limit <= 0)
        {
            limit = 50;
        }

        AutomatonDebug.Log($"DreamMirrorStore.ListMirrors: Entry - projectId={projectId ?? "null"}, limit={limit}");

        try
        {
            var db = ConfigDatabase.Instance;
            var sql = "SELECT Id, SessionId, ProjectId, Agent, UpdatedAt, IterationCount, LastDreamedAt FROM DreamConversationState";
            var parameters = new List<SqliteParameter>();

            if (!string.IsNullOrEmpty(projectId))
            {
                sql += " WHERE ProjectId = @ProjectId";
                parameters.Add(new SqliteParameter("@ProjectId", projectId));
            }

            sql += " ORDER BY UpdatedAt DESC LIMIT @Limit";
            parameters.Add(new SqliteParameter("@Limit", limit));

            var rows = db.Query(sql, parameters.ToArray());
            var result = rows.Select(r => new DreamMirrorSummary
            {
                SourceSessionId = r.TryGetValue("SessionId", out var sid) ? sid as string ?? string.Empty : string.Empty,
                ProjectId = r.TryGetValue("ProjectId", out var pid) ? pid as string : null,
                Title = r.TryGetValue("Agent", out var agent) ? agent as string ?? string.Empty : string.Empty,
                UpdatedAt = r.TryGetValue("UpdatedAt", out var updatedRaw) ? updatedRaw as string ?? string.Empty : string.Empty,
                IterationCount = r.TryGetValue("IterationCount", out var iterRaw) && iterRaw != null ? Convert.ToInt32(iterRaw) : 0,
                LastDreamedAt = r.TryGetValue("LastDreamedAt", out var lastRaw) ? lastRaw as string ?? string.Empty : string.Empty
            }).ToList();

            AutomatonDebug.Log($"DreamMirrorStore.ListMirrors: Exit - returned {result.Count} mirrors");
            return result;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DreamMirrorStore.ListMirrors: Failed - {ex.Message}");
            return [];
        }
    }
}

public sealed class DreamMirrorMessage
{
    public string Id { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
}

public sealed class DreamMirror
{
    public string SourceSessionId { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
    public int IterationCount { get; set; }
    public string LastDreamedAt { get; set; } = string.Empty;
    public List<DreamMirrorMessage> Messages { get; set; } = [];
}

public sealed class DreamMirrorSummary
{
    public string SourceSessionId { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
    public int IterationCount { get; set; }
    public string LastDreamedAt { get; set; } = string.Empty;
}
