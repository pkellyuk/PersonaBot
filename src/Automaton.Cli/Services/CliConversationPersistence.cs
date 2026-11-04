using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

/// <summary>CLI recovery journal; canonical conversations still use the shared persistence contract.</summary>
internal sealed class CliConversationPersistence
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly ConversationPersistenceService _canonical;
    private readonly ConfigDatabase _database;
    private ConversationState? _metadata;
    private bool _turnOwnsGate;
    internal bool OwnsTurnGate => _turnOwnsGate;
    internal string StateId { get; }
    internal string? RecoveryNotice { get; private set; }

    internal CliConversationPersistence(string stateId = "desktop_default", string? projectId = null)
    {
        StateId = stateId;
        _database = ConfigDatabase.Instance;
        _database.Execute("""
            CREATE TABLE IF NOT EXISTS CliConversationRecovery (
                StateId TEXT PRIMARY KEY, BaseRevision INTEGER NOT NULL,
                Snapshot TEXT NOT NULL, ActiveToolCallId TEXT, CapturedAt TEXT NOT NULL)
            """);
        var owner = _database.Query("SELECT ProjectId FROM ConversationState WHERE Id = @id", Id()).FirstOrDefault();
        if (projectId == null && owner != null) projectId = owner["ProjectId"] as string;
        if (projectId == null && owner == null)
        {
            var checkpoint = _database.Query("SELECT Snapshot FROM CliConversationRecovery WHERE StateId = @id", Id()).FirstOrDefault();
            if (checkpoint?["Snapshot"] is string json)
                projectId = JsonSerializer.Deserialize<ConversationState>(json, Json)?.ProjectId;
        }
        _canonical = new(stateId, projectId);
    }

    internal async Task<ConversationState?> LoadStateAsync()
    {
        using var lease = await ConversationExecutionGate.EnterAsync(StateId, CancellationToken.None);
        return await LoadStateCoreAsync();
    }

    private async Task<ConversationState?> LoadStateCoreAsync()
    {
        var state = await _canonical.LoadStateAsync();
        if (state != null) CliAttachmentPersistence.Hydrate(state);
        // The shared loader reads its normalized columns. Preserve additional
        // metadata from its full blob when the CLI doesn't expose those controls.
        var raw = _database.Query("SELECT State FROM ConversationState WHERE Id = @id", Id()).FirstOrDefault();
        if (raw != null && state == null)
            throw new IOException("The saved conversation could not be read. Its data and recovery checkpoint have been preserved.");
        if (state != null && raw?["State"] is string json)
        {
            var complete = JsonSerializer.Deserialize<ConversationState>(json, Json);
            if (complete != null)
            {
                state.DisplayName = complete.DisplayName;
                state.Version = complete.Version;
            }
        }
        _metadata = state == null ? null : Metadata(state);
        RecoveryNotice = null;
        var row = _database.Query("SELECT * FROM CliConversationRecovery WHERE StateId = @id", Id()).FirstOrDefault();
        if (row == null) return state;
        var recovered = JsonSerializer.Deserialize<ConversationState>((string)row["Snapshot"]!, Json)
            ?? throw new IOException("The CLI recovery checkpoint is unreadable. It has been preserved.");
        var baseline = Convert.ToInt64(row["BaseRevision"]);
        if ((state?.Revision ?? 0) > baseline)
        {
            // A crash after a successful commit but before journal deletion is
            // harmless. Compare the canonical blob, avoiding projection defaults.
            var committed = raw?["State"] is string saved ? JsonSerializer.Deserialize<ConversationState>(saved, Json) : null;
            if (committed == null || Comparable(committed) != Comparable(recovered))
                throw new IOException("The conversation changed after its recovery checkpoint. Both versions are preserved; reopen after resolving the CLI recovery conflict.");
            DeleteCheckpoint();
            return state;
        }
        ClosePendingTools(recovered.Messages, row["ActiveToolCallId"] as string);
        RecoveryNotice = "Recovered an interrupted CLI turn. Partial replies may be incomplete. Tool calls were not replayed; inspect uncertain outcomes before retrying.";
        if (recovered.StatusText != "Interrupted turn recovered")
            recovered.Messages.Add(new Message { Id = Guid.NewGuid().ToString(), Role = "system", Content = RecoveryNotice });
        recovered.IsProcessing = false;
        recovered.StatusText = "Interrupted turn recovered";
        // Persist the repaired version in the journal before committing, so even
        // a second interruption between these writes cannot duplicate the notice.
        WriteCheckpoint(recovered, null, baseline);
        var durableRecovery = CliAttachmentPersistence.Durable(recovered);
        if (!await _canonical.SaveStateAsync(durableRecovery))
            throw new IOException("Recovered work could not be committed. Its CLI checkpoint has been preserved.");
        recovered.Revision = durableRecovery.Revision; recovered.LastSavedAt = durableRecovery.LastSavedAt;
        _metadata = Metadata(recovered);
        DeleteCheckpoint();
        CliAttachmentPersistence.Hydrate(recovered);
        return recovered;
    }

    internal ConversationState CreateState(ToolContext context)
    {
        var state = _metadata == null ? new ConversationState() : Clone(_metadata);
        state.SessionId = context.SessionId;
        state.MessageId = context.MessageId;
        state.Agent = context.Agent;
        state.Directory = context.Directory;
        state.Worktree = context.Worktree;
        state.ProjectId = context.ProjectId;
        state.Messages = context.Messages;
        state.IsProcessing = false;
        state.StatusText = null;
        return state;
    }

    internal async Task<IDisposable> BeginTurnAsync(CancellationToken token, long? ownedCalendarRevision = null,
        Func<CliConversationPersistence, ConversationState, Task>? reload = null)
    {
        var gate = await ConversationExecutionGate.EnterAsync(StateId, token);
        try
        {
            if (ownedCalendarRevision.HasValue && reload != null && (_metadata?.Revision ?? 0) < ownedCalendarRevision.Value &&
                _database.ExecuteScalar<long>("SELECT COALESCE(MAX(Revision), 0) FROM ConversationState WHERE Id=@id", Id()) == ownedCalendarRevision.Value)
            {
                // Reload only the exact revision observed at completion of our
                // own scheduled run. A later writer still fails CheckRevision.
                var refreshed = new CliConversationPersistence(StateId, _metadata?.ProjectId);
                var state = await refreshed.LoadStateCoreAsync();
                if (state == null || state.Revision != ownedCalendarRevision.Value)
                    throw new IOException("The scheduled conversation changed while being reloaded. Reopen it before continuing.");
                token.ThrowIfCancellationRequested();
                await reload(refreshed, state);
                refreshed._turnOwnsGate = true;
                return new TurnLease(refreshed, gate);
            }
            CheckRevision();
            _turnOwnsGate = true;
            return new TurnLease(this, gate);
        }
        catch { gate.Dispose(); throw; }
    }

    internal void Checkpoint(ConversationState state, string? activeToolCallId = null)
    {
        CheckRevision();
        WriteCheckpoint(state, activeToolCallId, _metadata?.Revision ?? 0);
    }

    internal async Task<bool> SaveStateAsync(ConversationState state)
    {
        using var gate = _turnOwnsGate ? null : await ConversationExecutionGate.EnterAsync(StateId, CancellationToken.None);
        Checkpoint(state);
        var durable = CliAttachmentPersistence.Durable(state);
        if (!await _canonical.SaveStateAsync(durable)) return false;
        state.Revision = durable.Revision; state.LastSavedAt = durable.LastSavedAt; state.ProjectId = durable.ProjectId;
        _metadata = Metadata(durable);
        DeleteCheckpoint();
        return true;
    }

    private void CheckRevision()
    {
        var current = _database.ExecuteScalar<long>("SELECT COALESCE(MAX(Revision), 0) FROM ConversationState WHERE Id = @id", Id());
        if (current != (_metadata?.Revision ?? 0))
            throw new IOException("This conversation was updated elsewhere. Reopen the chat before continuing; the newer version was not overwritten.");
    }

    private void WriteCheckpoint(ConversationState state, string? activeToolCallId, long baseline)
        => _database.Execute("""
            INSERT INTO CliConversationRecovery (StateId, BaseRevision, Snapshot, ActiveToolCallId, CapturedAt)
            VALUES (@id, @revision, @snapshot, @tool, @time)
            ON CONFLICT(StateId) DO UPDATE SET BaseRevision=excluded.BaseRevision,
                Snapshot=excluded.Snapshot, ActiveToolCallId=excluded.ActiveToolCallId, CapturedAt=excluded.CapturedAt
            """, Id(), new("@revision", baseline), new("@snapshot", JsonSerializer.Serialize(CliAttachmentPersistence.Durable(state), Json)),
            new("@tool", activeToolCallId ?? (object)DBNull.Value), new("@time", DateTimeOffset.UtcNow.ToString("O")));

    private void DeleteCheckpoint() => _database.Execute("DELETE FROM CliConversationRecovery WHERE StateId = @id", Id());
    private SqliteParameter Id() => new("@id", StateId);
    private static ConversationState Clone(ConversationState state) => JsonSerializer.Deserialize<ConversationState>(JsonSerializer.Serialize(state, Json), Json)!;
    private static ConversationState Metadata(ConversationState state)
    {
        var clone = CliAttachmentPersistence.Durable(state);
        clone.Messages.Clear();
        return clone;
    }
    private static string Comparable(ConversationState state)
    {
        var clone = CliAttachmentPersistence.Durable(state);
        clone.Revision = 0;
        clone.LastSavedAt = default;
        return JsonSerializer.Serialize(clone, Json);
    }

    internal static void ClosePendingTools(List<Message> messages, string? activeToolCallId, bool imported = false)
    {
        var completed = messages.Where(message => message.Role == "tool").SelectMany(message => message.Parts)
            .Where(part => part.Type == "tool").Select(part => part.CallId).ToHashSet();
        var missing = messages.Where(message => message.Role == "assistant").SelectMany(message => message.Parts)
            .Where(part => part.Type == "tool" && !string.IsNullOrWhiteSpace(part.CallId) && !completed.Contains(part.CallId)).ToList();
        foreach (var part in missing)
        {
            var reason = imported
                ? "Imported incomplete call. Outcome unknown: side effects may have occurred on the source device. Inspect the result before retrying; this call was not replayed."
                : part.CallId == activeToolCallId
                ? "Interrupted while executing. Outcome unknown: side effects may have occurred. Inspect the result before retrying; this call was not replayed."
                : "Not executed: the turn stopped before this call began. This call was not replayed.";
            messages.Add(ConversationMessageFactory.CreateToolErrorMessage(new ToolCallRequest
            {
                Id = part.CallId!, Tool = part.Tool ?? string.Empty, Arguments = JsonSerializer.Serialize(part.State?.Input ?? [])
            }, new OperationCanceledException(reason)));
        }
    }

    private sealed class TurnLease(CliConversationPersistence owner, IDisposable gate) : IDisposable
    {
        public void Dispose() { owner._turnOwnsGate = false; gate.Dispose(); }
    }
}
