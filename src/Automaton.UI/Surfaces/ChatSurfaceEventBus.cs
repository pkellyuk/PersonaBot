using System;
using System.Collections.Generic;
using Automaton.Core.Services;

namespace Automaton.UI.Surfaces;

/// <summary>
/// In-process semantic event bus for chat surfaces. Owns per-conversation
/// sequence numbering and dispatches every published
/// <see cref="ChatSurfaceEvent"/> to subscribers.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW spec §4 (Semantic Event Bus).
/// <para>
/// All access to the per-conversation sequence counter is serialised through a
/// private lock so that concurrent publishers from background tasks cannot
/// produce duplicate or out-of-order sequence numbers.
/// </para>
/// </remarks>
public sealed class ChatSurfaceEventBus
{
    private readonly object _seqLock = new();
    private readonly Dictionary<string, long> _nextSeqByConversation = new();

    /// <summary>
    /// Raised after <see cref="Publish"/> has assigned a sequence number
    /// (when needed) to <see cref="ChatSurfaceEvent"/>s.
    /// </summary>
    public event Action<ChatSurfaceEvent>? EventPublished;

    /// <summary>
    /// Publishes <paramref name="evt"/> to all subscribers. If
    /// <see cref="ChatSurfaceEvent.Seq"/> is zero, a fresh per-conversation
    /// sequence number is assigned before the event is dispatched.
    /// </summary>
    /// <param name="evt">The event to publish. No-op when <see langword="null"/>.</param>
    public void Publish(ChatSurfaceEvent evt)
    {
        if (evt is null)
        {
            return;
        }

        AutomatonDebug.Log($"ChatSurfaceEventBus.Publish enter type={evt.GetType().Name} conversationId={evt.ConversationId}");

        ChatSurfaceEvent dispatched;
        if (evt.Seq == 0)
        {
            long next;
            lock (_seqLock)
            {
                _nextSeqByConversation.TryGetValue(evt.ConversationId, out long current);
                next = current + 1;
                _nextSeqByConversation[evt.ConversationId] = next;
            }

            dispatched = evt with { Seq = next };
        }
        else
        {
            dispatched = evt;
        }

        EventPublished?.Invoke(dispatched);

        AutomatonDebug.Log($"ChatSurfaceEventBus.Publish exit type={dispatched.GetType().Name} conversationId={dispatched.ConversationId} seq={dispatched.Seq}");
    }
}
