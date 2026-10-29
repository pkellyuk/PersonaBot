using System.Collections.ObjectModel;
using System;
using System.Collections.Generic;
using System.Threading;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.UI.Models;

/// <summary>
/// Represents a queued input item in a chat session message queue.
/// </summary>
/// <param name="Id">Unique identifier for the queued item</param>
/// <param name="Text">The message text</param>
/// <param name="CreatedAt">When the item was queued</param>
public readonly record struct QueuedInputItem(string Id, string Text, DateTimeOffset CreatedAt);

public class ChatSessionState
{
    public required string Key { get; init; }

    public required string WorkingDirectory { get; init; }

    public required string PersistencePath { get; init; }

    public required ResettableObservableCollection<ChatMessage> Messages { get; init; }

    public required ToolContext Context { get; set; }

    public required ConversationPersistenceService PersistenceService { get; set; }

    public bool IsRemoteConversation { get; set; }

    public ConnectedDeviceInfo? RemoteDevice { get; set; }

    public string? RemoteThreadId { get; set; }

    public string? RemoteThreadLabel { get; set; }

    public string? RemoteDirectory { get; set; }

    public bool IsLoaded { get; set; }

    public bool IsProcessing { get; set; }

    /// <summary>
    /// True while this chat's context is being compacted. The chat takes no new input until
    /// it is over, and its busy indicator shows amber.
    /// </summary>
    public bool IsCompacting { get; set; }

    /// <summary>
    /// Transcript-only sessions, such as Director workers opened from the roster, must not
    /// accept input or apply chat-model settings back to the underlying worker state.
    /// </summary>
    public bool IsReadOnly { get; set; }

    public string StatusText { get; set; } = "Ready";

    public string ContextUsage { get; set; } = "Context: 0 tokens";

    /// <summary>
    /// True once the process that actually owns this conversation's context has reported its
    /// own context figure. Turns that run over the protocol path keep their real messages in
    /// the conversation service, not in <see cref="Context"/>, so recomputing the number here
    /// would measure a stale shell - a fresh chat holds only the system prompt - and report a
    /// fraction of the truth. Once the owner has spoken, its number stands.
    /// </summary>
    public bool ContextUsageFromHost { get; set; }

    /// <summary>
    /// The last context figure written to the log for this chat. The figure is recomputed on
    /// every streaming batch, so without this a settled conversation repeats one identical
    /// line thousands of times - 1,732 of them in the session that exposed the counting bug -
    /// and buries the transitions that actually explain what happened.
    /// </summary>
    public string? LastLoggedContextUsage { get; set; }

    public CancellationTokenSource? GenerationCancellation { get; set; }

    public bool UserCancellationRequested { get; set; }

    public bool IsAtBottom { get; set; } = true;

    public bool ShowScrollArrow { get; set; }

    public bool ShowScrollUpArrow { get; set; }

    public double ScrollOffsetY { get; set; }

    public bool UseRolesEnabled { get; set; }

    public bool ShowThinkingEnabled { get; set; } = true;

    public bool ShowToolCallsEnabled { get; set; } = true;

    public bool CollapseThinkingEnabled { get; set; } = true;

    public bool CollapseToolCallsEnabled { get; set; } = true;

    public string? SelectedProviderKey { get; set; }

    public string? SelectedModelId { get; set; }

    /// <summary>
    /// The provider that actually served this conversation, as reported by whoever
    /// ran the turn. Not the same thing as <see cref="SelectedProviderKey"/>, which
    /// is only what this side asked for - the host substitutes when it cannot honour
    /// the request, and for a long time said nothing about having done so.
    /// </summary>
    public string? ResolvedProviderKey { get; set; }

    /// <summary>The model id actually sent to that provider.</summary>
    public string? ResolvedModelId { get; set; }

    /// <summary>The endpoint the turn was sent to.</summary>
    public string? ResolvedBaseUrl { get; set; }

    /// <summary>Why the host could not honour the requested provider, when it could not.</summary>
    public string? ModelSubstitutionReason { get; set; }

    /// <summary>
    /// True when this side's copy of the conversation is behind the host's - set when a turn
    /// is stopped part-way, because the host keeps the partial reply and this copy was last
    /// reconciled before the turn began. While set, saves from here must not rewrite the
    /// stored messages, or they would prune what the host kept.
    /// </summary>
    public bool ContextResyncPending { get; set; }

    /// <summary>
    /// Per-chat thinking level (<c>none</c>/<c>low</c>/<c>medium</c>/<c>high</c>).
    /// Null leaves the provider's own configured effort untouched.
    /// </summary>
    public string? ReasoningEffort { get; set; }

    /// <summary>Per-chat reply length, <c>terse</c> or <c>verbose</c>; null is normal.</summary>
    public string? Verbosity { get; set; }

    /// <summary>The model's working task list for this chat (the task_list tool); empty when it has none.</summary>
    public List<Automaton.Core.Services.TaskLists.TaskListItem> TaskItems { get; set; } = [];

    public List<ChatModelOption> RemoteAvailableModels { get; set; } = [];

    public string? ThreadId { get; set; }

    /// <summary>True when the remote transcript was truncated because it had more messages than the initial load limit.</summary>
    public bool HasOlderMessages { get; set; }

    /// <summary>Total message count from the remote side (including messages not yet loaded in the UI).</summary>
    public int RemoteTotalMessageCount { get; set; }

    /// <summary>How many messages have been loaded from the remote side so far.</summary>
    public int RemoteLoadedCount { get; set; }

    /// <summary>Newest remote conversation revision applied to this session.</summary>
    public long RemoteConversationRevision { get; set; }

    /// <summary>Pre-formatted display text for the "load older" banner.</summary>
    public string? OlderMessageDisplayText { get; set; }

    /// <summary>Messages queued while this session is processing.</summary>
    public List<QueuedInputItem> QueuedInputs { get; } = [];

    /// <summary>
    /// The predicted next message shown as the chat box placeholder (SUGGESTREPLY.md), or null.
    /// Never persisted: it describes this moment of the conversation and nothing after it.
    /// </summary>
    public string? ReplySuggestion { get; set; }

    /// <summary>Cancels the suggestion request still in flight for this session, if any.</summary>
    public CancellationTokenSource? ReplySuggestionCancellation { get; set; }

    /// <summary>
    /// True from the moment this side sends a turn to the host until that send has ended.
    /// A transcript load that fails meanwhile must not replace the messages, because the
    /// turn is streaming into them.
    /// </summary>
    public bool IsRemoteTurnInFlight { get; set; }

    private long _transcriptLoadGeneration;
    private long _lastSucceededTranscriptLoadGeneration;

    /// <summary>Numbers a transcript load as it starts, so its outcome can be told from a newer one's.</summary>
    public long BeginTranscriptLoad() => Interlocked.Increment(ref _transcriptLoadGeneration);

    /// <summary>Records that the load numbered <paramref name="generation"/> applied its transcript.</summary>
    public void MarkTranscriptLoadSucceeded(long generation)
    {
        long current;
        do
        {
            current = Interlocked.Read(ref _lastSucceededTranscriptLoadGeneration);
            if (generation <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _lastSucceededTranscriptLoadGeneration, generation, current) != current);
    }

    /// <summary>
    /// Why the failure of the load numbered <paramref name="generation"/> must not replace the
    /// visible messages with an error, or null when it may. On 29 Oct 2026 a load sent while the
    /// mesh was reconnecting timed out 60 seconds later, after a newer load had shown the chat
    /// and a turn had begun streaming into it, and wiped the lot.
    /// </summary>
    public string? WhyTranscriptLoadFailureIsStale(long generation, bool silent)
    {
        var latest = Interlocked.Read(ref _transcriptLoadGeneration);
        var succeeded = Interlocked.Read(ref _lastSucceededTranscriptLoadGeneration);
        if (succeeded > generation)
        {
            return $"newer load #{succeeded} already succeeded";
        }

        if (latest > generation)
        {
            return $"newer load #{latest} has started and will report for itself";
        }

        if (IsRemoteTurnInFlight)
        {
            return "a turn is streaming into this chat";
        }

        if (silent)
        {
            return "background refresh; the messages on screen stay";
        }

        return null;
    }
}
