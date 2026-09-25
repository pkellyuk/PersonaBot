using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;

namespace Automaton.UI.Surfaces;

/// <summary>
/// Live producer that bridges the cross-service <see cref="SystemEvents"/>
/// stream (assistant text deltas, tool calls, compaction lifecycle, and
/// generation status) into the in-process <see cref="ChatSurfaceEventBus"/>
/// that the web Shell subscribes to so it can render the REAL conversation
/// rather than a synthetic one.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW spec §4 (Semantic Event Bus) producer half. One producer is
/// owned by the host (typically the chat view-model or composition root) and
/// shared across every active surface. Subscription is idempotent: a second
/// <see cref="Start"/> call is a no-op, and <see cref="Stop"/> can be called
/// at any time even if <see cref="Start"/> was never invoked.
/// <para>
/// Live streaming deltas already contain any <c><think></c> markers inline
/// (post-decode), so <see cref="TextDelta"/> carries them for now; splitting
/// reasoning out into dedicated <see cref="ReasoningDelta"/> events is a
/// later refinement that can happen here without changing the bus contract.
/// </para>
/// </remarks>
public sealed class ChatSurfaceProducer : IDisposable
{
    private static readonly JsonElement EmptyJsonObject = JsonDocument.Parse("{}").RootElement.Clone();

    private readonly ChatSurfaceEventBus _bus;
    private readonly HashSet<string> _seenMessageIds = new();
    private readonly Dictionary<string, string> _lastCallIdByConversation = new();
    private readonly Dictionary<string, string> _lastAssistantMessageId = new();
    private readonly Dictionary<string, string> _lastUserMessageShown = new();
    private long _toolSeq;
    private long _userSeq;
    private bool _started;
    private bool _disposed;

    /// <summary>
    /// Creates a new producer bound to <paramref name="bus"/>. The producer
    /// does not subscribe to <see cref="SystemEvents"/> until
    /// <see cref="Start"/> is invoked.
    /// </summary>
    /// <param name="bus">The semantic event bus to publish to.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="bus"/> is <see langword="null"/>.</exception>
    public ChatSurfaceProducer(ChatSurfaceEventBus bus)
    {
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
    }

    /// <summary>
    /// Subscribes to the underlying <see cref="SystemEvents"/> sources.
    /// Calling this more than once without an intervening <see cref="Stop"/>
    /// is a no-op.
    /// </summary>
    public void Start()
    {
        if (_started)
        {
            return;
        }

        SystemEvents.OnConversationStreamingUpdated += OnStreaming;
        SystemEvents.OnConversationStreamEvent += OnStreamEvent;
        SystemEvents.OnConversationGenerationStatusChanged += OnStatus;

        _started = true;
        AutomatonDebug.Log("ChatSurfaceProducer: subscribed to SystemEvents");
    }

    /// <summary>
    /// Unsubscribes from the underlying <see cref="SystemEvents"/> sources.
    /// Idempotent and safe to call when <see cref="Start"/> was never invoked.
    /// </summary>
    public void Stop()
    {
        if (!_started)
        {
            return;
        }

        SystemEvents.OnConversationStreamingUpdated -= OnStreaming;
        SystemEvents.OnConversationStreamEvent -= OnStreamEvent;
        SystemEvents.OnConversationGenerationStatusChanged -= OnStatus;

        _started = false;
        AutomatonDebug.Log("ChatSurfaceProducer: unsubscribed from SystemEvents");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Stop();
        _disposed = true;
    }

    // -----------------------------------------------------------------------
    // Handlers
    // -----------------------------------------------------------------------

    private void OnStreaming(ConversationStreamingEventInfo info)
    {
        try
        {
            if (info is null)
            {
                return;
            }

            string cid = info.StateId;
            string mid = info.MessageId;
            if (string.IsNullOrEmpty(cid) || string.IsNullOrEmpty(mid))
            {
                return;
            }

            // Remember the active assistant message so tool-call events (which
            // carry no message id of their own) can be attached to it.
            _lastAssistantMessageId[cid] = mid;

            if (_seenMessageIds.Add(cid + "|" + mid))
            {
                // Emit the user's message once, just before the assistant turn it
                // triggered, so the web Shell shows both sides of the exchange.
                string userMsg = info.UserMessage ?? string.Empty;
                if (!string.IsNullOrEmpty(userMsg) &&
                    (!_lastUserMessageShown.TryGetValue(cid, out string? prevUser) || prevUser != userMsg))
                {
                    _lastUserMessageShown[cid] = userMsg;
                    string uid = "u_" + (++_userSeq);
                    _bus.Publish(new MessageStarted(uid, ChatMessage.ChatMessageKind.User) { ConversationId = cid });
                    _bus.Publish(new TextDelta(uid, userMsg) { ConversationId = cid });
                    _bus.Publish(new MessageFinished(uid, null, null) { ConversationId = cid });
                }

                _bus.Publish(new MessageStarted(mid, ChatMessage.ChatMessageKind.Assistant) { ConversationId = cid });
            }

            if (!string.IsNullOrEmpty(info.Delta))
            {
                _bus.Publish(new TextDelta(mid, info.Delta) { ConversationId = cid });
            }

            if (info.IsFinal)
            {
                _bus.Publish(new MessageFinished(mid, null, null) { ConversationId = cid });
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"ChatSurfaceProducer.OnStreaming: swallowed exception {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnStreamEvent(ConversationStreamEventInfo info)
    {
        try
        {
            if (info is null)
            {
                return;
            }

            RemoteConversationStreamEvent se = info.StreamEvent;
            if (se is null)
            {
                return;
            }

            string cid = info.StateId;
            switch (se.Kind)
            {
                case "tool_call_started":
                {
                    string callId = "tc_" + (++_toolSeq);
                    _lastCallIdByConversation[cid] = callId;
                    string toolMid = _lastAssistantMessageId.TryGetValue(cid, out string? amid) ? amid : string.Empty;
                    JsonElement args = se.ToolArguments is null
                        ? EmptyJsonObject
                        : JsonSerializer.SerializeToElement(se.ToolArguments);
                    _bus.Publish(new ToolCallStarted(toolMid, callId, se.ToolName ?? "tool", args) { ConversationId = cid });
                    break;
                }
                case "tool_call_completed":
                {
                    string callId = _lastCallIdByConversation.TryGetValue(cid, out string? existing)
                        ? existing
                        : "tc_" + (++_toolSeq);
                    JsonElement result = se.ToolResult is null
                        ? EmptyJsonObject
                        : JsonSerializer.SerializeToElement(se.ToolResult);
                    _bus.Publish(new ToolCallCompleted(callId, result) { ConversationId = cid });
                    break;
                }
                case "tool_call_failed":
                {
                    string callId = _lastCallIdByConversation.TryGetValue(cid, out string? existing) ? existing : string.Empty;
                    _bus.Publish(new ToolCallFailed(callId, se.ErrorMessage ?? "error") { ConversationId = cid });
                    break;
                }
                case "tool_progress":
                    // A long tool's progress ("Making the song 45%") belongs on the status line.
                    _bus.Publish(new GenerationStatus(true, StreamEventDescriber.Describe(se)) { ConversationId = cid });
                    break;
                case "compaction_started":
                    _bus.Publish(new CompactionStarted(se.EstimatedTokens ?? 0, se.TriggerTokens ?? 0, se.LimitTokens ?? 0) { ConversationId = cid });
                    break;
                case "compaction_completed":
                    _bus.Publish(new CompactionCompleted(se.FinalTokens ?? 0, se.LimitTokens ?? 0) { ConversationId = cid });
                    break;
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"ChatSurfaceProducer.OnStreamEvent: swallowed exception {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnStatus(ConversationGenerationStatusEventInfo info)
    {
        try
        {
            if (info is null)
            {
                return;
            }

            _bus.Publish(new GenerationStatus(info.IsProcessing, info.StatusText ?? string.Empty) { ConversationId = info.StateId });
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"ChatSurfaceProducer.OnStatus: swallowed exception {ex.GetType().Name}: {ex.Message}");
        }
    }
}
