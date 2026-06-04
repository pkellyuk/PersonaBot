using System.Collections.Generic;
using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.UI.Models;

namespace Automaton.UI.Surfaces;

/// <summary>
/// Root of the semantic event hierarchy published on <see cref="ChatSurfaceEventBus"/>.
/// Every concrete event carries the <see cref="ConversationId"/> it belongs to
/// and a monotonically increasing <see cref="Seq"/> assigned by the bus.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW spec §4 (Semantic Event Bus).
/// <para>
/// The base type deliberately exposes <see cref="ConversationId"/> and
/// <see cref="Seq"/> as non-positional <c>init</c> properties (rather than
/// primary-constructor parameters) so that derived positional records can
/// declare only their own event-specific payload while still inheriting both
/// fields and benefiting from record <c>with</c>-expression semantics used by
/// the bus for sequence assignment.
/// </para>
/// </remarks>
public abstract record ChatSurfaceEvent
{
    /// <summary>
    /// Identifier of the conversation this event belongs to. Producers may
    /// leave this as <see cref="string.Empty"/>; the bus preserves whatever
    /// value is supplied.
    /// </summary>
    public string ConversationId { get; init; } = string.Empty;

    /// <summary>
    /// Monotonic sequence number assigned per <see cref="ConversationId"/> by
    /// <see cref="ChatSurfaceEventBus"/>. A value of zero means "not yet
    /// sequenced" and the bus will replace it with the next number for the
    /// conversation before raising the event to subscribers.
    /// </summary>
    public long Seq { get; init; }
}

/// <summary>
/// Lightweight, self-contained transcript message used by
/// <see cref="TranscriptReset"/> to seed a fresh surface. Deliberately
/// independent of the internal transcript types so the bus can carry a
/// transcript snapshot without coupling to any specific view-model hierarchy.
/// </summary>
/// <param name="Role">Logical role label (e.g. "user", "assistant", "system").</param>
/// <param name="Content">Rendered text content of the message.</param>
public sealed record ChatSurfaceMessage(string Role, string Content);

/// <summary>
/// Signals that a new message has begun streaming.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4 (Semantic Event Bus — Message lifecycle).</remarks>
/// <param name="MessageId">Stable identifier of the new message.</param>
/// <param name="Role">Role/kind of the message being started.</param>
public sealed record MessageStarted(string MessageId, ChatMessage.ChatMessageKind Role) : ChatSurfaceEvent;

/// <summary>
/// Incremental text delta for a streaming message.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4.</remarks>
/// <param name="MessageId">Identifier of the message receiving the delta.</param>
/// <param name="Text">The text fragment to append.</param>
public sealed record TextDelta(string MessageId, string Text) : ChatSurfaceEvent;

/// <summary>
/// Incremental reasoning (chain-of-thought) delta for a streaming message.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4.</remarks>
/// <param name="MessageId">Identifier of the message receiving the delta.</param>
/// <param name="Text">The reasoning fragment to append.</param>
public sealed record ReasoningDelta(string MessageId, string Text) : ChatSurfaceEvent;

/// <summary>
/// Signals that the reasoning block for <paramref name="MessageId"/> is closed.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4.</remarks>
/// <param name="MessageId">Identifier of the message whose reasoning closed.</param>
public sealed record ReasoningClosed(string MessageId) : ChatSurfaceEvent;

/// <summary>
/// Signals the start of a tool invocation.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4.</remarks>
/// <param name="MessageId">Identifier of the assistant message issuing the call.</param>
/// <param name="CallId">Stable identifier of the tool call.</param>
/// <param name="ToolName">Name of the tool being invoked.</param>
/// <param name="Args">Structured arguments supplied to the tool.</param>
public sealed record ToolCallStarted(string MessageId, string CallId, string ToolName, JsonElement Args) : ChatSurfaceEvent;

/// <summary>
/// Free-form progress text emitted while a tool is executing.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4.</remarks>
/// <param name="CallId">Identifier of the tool call reporting progress.</param>
/// <param name="Text">Human-readable progress fragment.</param>
public sealed record ToolCallProgress(string CallId, string Text) : ChatSurfaceEvent;

/// <summary>
/// Signals successful completion of a tool call.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4.</remarks>
/// <param name="CallId">Identifier of the completed tool call.</param>
/// <param name="Result">Structured result returned by the tool.</param>
public sealed record ToolCallCompleted(string CallId, JsonElement Result) : ChatSurfaceEvent;

/// <summary>
/// Signals failure of a tool call.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4.</remarks>
/// <param name="CallId">Identifier of the failed tool call.</param>
/// <param name="Error">Error message describing the failure.</param>
public sealed record ToolCallFailed(string CallId, string Error) : ChatSurfaceEvent;

/// <summary>
/// Carries a <see cref="CanvasDirectivePayload"/> instructing the surface to
/// create or mutate a canvas artifact.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §7 (Canvas Directives) routed through §4.</remarks>
/// <param name="MessageId">Identifier of the message that produced the directive.</param>
/// <param name="Payload">The canvas mutation to apply.</param>
public sealed record CanvasDirective(string MessageId, CanvasDirectivePayload Payload) : ChatSurfaceEvent;

/// <summary>
/// Signals that a context-compaction pass has begun.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4 (Compaction lifecycle).</remarks>
/// <param name="EstimatedTokens">Estimated current token count.</param>
/// <param name="TriggerTokens">Token threshold that triggered the compaction.</param>
/// <param name="LimitTokens">Hard token limit of the context window.</param>
public sealed record CompactionStarted(int EstimatedTokens, int TriggerTokens, int LimitTokens) : ChatSurfaceEvent;

/// <summary>
/// Signals that a context-compaction pass has completed.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4 (Compaction lifecycle).</remarks>
/// <param name="FinalTokens">Token count after compaction.</param>
/// <param name="LimitTokens">Hard token limit of the context window.</param>
public sealed record CompactionCompleted(int FinalTokens, int LimitTokens) : ChatSurfaceEvent;

/// <summary>
/// Signals that a streaming message has finished and carries the final
/// provider-reported metadata.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4 (Message lifecycle).</remarks>
/// <param name="MessageId">Identifier of the finished message.</param>
/// <param name="FinishReason">Provider-supplied finish reason, or <see langword="null"/> if unavailable.</param>
/// <param name="Usage">Token-usage summary, or <see langword="null"/> if unavailable.</param>
public sealed record MessageFinished(string MessageId, string? FinishReason, AIUsage? Usage) : ChatSurfaceEvent;

/// <summary>
/// Carries the overall generation busy/idle status of the host.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4 (Status events).</remarks>
/// <param name="IsBusy"><see langword="true"/> while a generation is in flight.</param>
/// <param name="StatusText">Human-readable status string for the UI.</param>
public sealed record GenerationStatus(bool IsBusy, string StatusText) : ChatSurfaceEvent;

/// <summary>
/// Replaces the surface's transcript with the supplied seed messages.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §4 (Transcript reset).</remarks>
/// <param name="Messages">Snapshot of messages to render.</param>
public sealed record TranscriptReset(IReadOnlyList<ChatSurfaceMessage> Messages) : ChatSurfaceEvent;
