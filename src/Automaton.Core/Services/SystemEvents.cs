using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// Static event aggregator for cross-service communication.
/// Provides a decoupled way for services to subscribe to system-wide events.
/// </summary>
public static class SystemEvents
{
    private static readonly object _lock = new();
    private static event Action<ConversationState>? _onConversationSaved;
    private static event Action<ConversationSavedEventInfo>? _onConversationSavedDetailed;
    private static event Action<ConversationStreamingEventInfo>? _onConversationStreamingUpdated;
    private static event Action<ConversationGenerationStatusEventInfo>? _onConversationGenerationStatusChanged;
    private static event Action? _onProjectTreeChanged;
    private static event Action? _onApplicationResumed;

    /// <summary>
    /// Event raised when a conversation state is saved.
    /// Subscribe to this to perform actions after conversation saves (e.g., indexing for search).
    /// </summary>
    public static event Action<ConversationState>? OnConversationSaved
    {
        add
        {
            AutomatonDebug.Log("SystemEvents: OnConversationSaved event handler added");
            lock (_lock)
            {
                _onConversationSaved += value;
            }
        }
        remove
        {
            AutomatonDebug.Log("SystemEvents: OnConversationSaved event handler removed");
            lock (_lock)
            {
                _onConversationSaved -= value;
            }
        }
    }

    public static event Action<ConversationSavedEventInfo>? OnConversationSavedDetailed
    {
        add
        {
            AutomatonDebug.Log("SystemEvents: OnConversationSavedDetailed event handler added");
            lock (_lock)
            {
                _onConversationSavedDetailed += value;
            }
        }
        remove
        {
            AutomatonDebug.Log("SystemEvents: OnConversationSavedDetailed event handler removed");
            lock (_lock)
            {
                _onConversationSavedDetailed -= value;
            }
        }
    }

    public static event Action<ConversationStreamingEventInfo>? OnConversationStreamingUpdated
    {
        add
        {
            AutomatonDebug.Log("SystemEvents: OnConversationStreamingUpdated event handler added");
            lock (_lock)
            {
                _onConversationStreamingUpdated += value;
            }
        }
        remove
        {
            AutomatonDebug.Log("SystemEvents: OnConversationStreamingUpdated event handler removed");
            lock (_lock)
            {
                _onConversationStreamingUpdated -= value;
            }
        }
    }

    public static event Action<ConversationGenerationStatusEventInfo>? OnConversationGenerationStatusChanged
    {
        add
        {
            AutomatonDebug.Log("SystemEvents: OnConversationGenerationStatusChanged event handler added");
            lock (_lock)
            {
                _onConversationGenerationStatusChanged += value;
            }
        }
        remove
        {
            AutomatonDebug.Log("SystemEvents: OnConversationGenerationStatusChanged event handler removed");
            lock (_lock)
            {
                _onConversationGenerationStatusChanged -= value;
            }
        }
    }


    public static event Action? OnProjectTreeChanged
    {
        add
        {
            AutomatonDebug.Log("SystemEvents: OnProjectTreeChanged event handler added");
            lock (_lock)
            {
                _onProjectTreeChanged += value;
            }
        }
        remove
        {
            AutomatonDebug.Log("SystemEvents: OnProjectTreeChanged event handler removed");
            lock (_lock)
            {
                _onProjectTreeChanged -= value;
            }
        }
    }

    public static event Action? OnApplicationResumed
    {
        add
        {
            AutomatonDebug.Log("SystemEvents: OnApplicationResumed event handler added");
            lock (_lock)
            {
                _onApplicationResumed += value;
            }
        }
        remove
        {
            AutomatonDebug.Log("SystemEvents: OnApplicationResumed event handler removed");
            lock (_lock)
            {
                _onApplicationResumed -= value;
            }
        }
    }

    /// <summary>
    /// Raises the OnConversationSaved event.
    /// Called by ConversationPersistenceService after a successful save.
    /// </summary>
    internal static void RaiseConversationSaved(ConversationState state)
    {
        if (state == null)
        {
            throw new ArgumentNullException(nameof(state));
        }
        
        AutomatonDebug.Log($"SystemEvents.RaiseConversationSaved: Entry - state.SessionId={state.SessionId}");
        Action<ConversationState>? handlers;
        Action<ConversationSavedEventInfo>? detailedHandlers;
        lock (_lock)
        {
            handlers = _onConversationSaved;
            detailedHandlers = _onConversationSavedDetailed;
        }
        handlers?.Invoke(state);
        detailedHandlers?.Invoke(new ConversationSavedEventInfo(string.Empty, state));
        AutomatonDebug.Log("SystemEvents.RaiseConversationSaved: Exiting");
    }

    internal static void RaiseConversationSaved(string stateId, ConversationState state)
    {
        if (state == null)
        {
            throw new ArgumentNullException(nameof(state));
        }
        
        AutomatonDebug.Log($"SystemEvents.RaiseConversationSaved(stateId): Entry - stateId={stateId}, state.SessionId={state.SessionId}");
        Action<ConversationState>? handlers;
        Action<ConversationSavedEventInfo>? detailedHandlers;
        lock (_lock)
        {
            handlers = _onConversationSaved;
            detailedHandlers = _onConversationSavedDetailed;
        }

        handlers?.Invoke(state);
        detailedHandlers?.Invoke(new ConversationSavedEventInfo(stateId, state));
        AutomatonDebug.Log("SystemEvents.RaiseConversationSaved(stateId): Exiting");
    }

    internal static void RaiseConversationStreamingUpdated(ConversationStreamingEventInfo info)
    {
        AutomatonDebug.Log($"SystemEvents.RaiseConversationStreamingUpdated: stateId={info.StateId}, messageId={info.MessageId}, deltaLength={info.Delta?.Length ?? 0}, contentLength={info.Content?.Length ?? 0}, isFinal={info.IsFinal}");
        Action<ConversationStreamingEventInfo>? handlers;
        lock (_lock)
        {
            handlers = _onConversationStreamingUpdated;
        }

        handlers?.Invoke(info);
    }

    internal static void RaiseConversationGenerationStatusChanged(ConversationGenerationStatusEventInfo info)
    {
        AutomatonDebug.Log($"SystemEvents.RaiseConversationGenerationStatusChanged: stateId={info.StateId}, isProcessing={info.IsProcessing}, status={info.StatusText}");
        Action<ConversationGenerationStatusEventInfo>? handlers;
        lock (_lock)
        {
            handlers = _onConversationGenerationStatusChanged;
        }

        handlers?.Invoke(info);
    }

    public static void RaiseProjectTreeChanged()
    {
        AutomatonDebug.Log("SystemEvents.RaiseProjectTreeChanged: Entry");
        Action? handlers;
        lock (_lock)
        {
            handlers = _onProjectTreeChanged;
        }

        handlers?.Invoke();
        AutomatonDebug.Log("SystemEvents.RaiseProjectTreeChanged: Exiting");
    }

    public static void RaiseApplicationResumed()
    {
        AutomatonDebug.Log("SystemEvents.RaiseApplicationResumed: Entry");
        Action? handlers;
        lock (_lock)
        {
            handlers = _onApplicationResumed;
        }

        handlers?.Invoke();
        AutomatonDebug.Log("SystemEvents.RaiseApplicationResumed: Exiting");
    }
}

public sealed record ConversationSavedEventInfo(string StateId, ConversationState State);

public sealed record ConversationStreamingEventInfo(
    string StateId,
    string MessageId,
    string Role,
    string Content,
    string Delta,
    bool IsFinal,
    string? UserMessage = null);

public sealed record ConversationGenerationStatusEventInfo(
    string StateId,
    bool IsProcessing,
    string StatusText);
