using System;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.UI.Services.LiveVoice;

namespace Automaton.UI.Services;

/// <summary>
/// A phone's live voice conversation as <see cref="RemoteDirectorHost"/> runs it: with the Director
/// (its voice loop, perhaps scoped to a chat), or with a chat's own model (XADVPS.md §0f). The host
/// forwards what each one reports to the phone the same way, and stops either the same way.
/// </summary>
public interface IRemoteLiveConversation
{
    /// <summary>What it is doing: a state word for the client to colour ("listening", "thinking"...) and the line to show.</summary>
    event Action<string, string>? StatusChanged;

    /// <summary>The words heard so far in the turn being spoken.</summary>
    event Action<string>? Partial;

    /// <summary>A finished turn of the person's.</summary>
    event Action<string>? Heard;

    /// <summary>A reply, as text, once spoken.</summary>
    event Action<string>? Said;

    /// <summary>It ended by itself (the servers failed, say), with why.</summary>
    event Action<string>? Ended;

    void Start();

    void Stop();
}

/// <summary>The Director's voice loop as a live conversation; scoped to a chat while it runs, when given one.</summary>
public sealed class DirectorLiveConversation : IRemoteLiveConversation
{
    private readonly DirectorVoiceLoop _loop;
    private readonly Action? _onStop;

    /// <param name="loop">The loop, made for a remote client.</param>
    /// <param name="onStop">Undoes what scoping it did, once it stops.</param>
    public DirectorLiveConversation(DirectorVoiceLoop loop, Action? onStop = null)
    {
        _loop = loop ?? throw new ArgumentNullException(nameof(loop));
        _onStop = onStop;
        _loop.StatusChanged += status => StatusChanged?.Invoke(StateOf(status), status);
        _loop.RecognitionBufferChanged += partial => Partial?.Invoke(partial);
        _loop.Heard += text => Heard?.Invoke(text);
        _loop.Said += text => Said?.Invoke(text);
        _loop.Ignored += text => AutomatonDebug.Log($"DirectorLiveConversation: live turn ignored by the voice filter: {text}");
        _loop.RemoteEnded += reason => Ended?.Invoke(reason);
    }

    public event Action<string, string>? StatusChanged;
    public event Action<string>? Partial;
    public event Action<string>? Heard;
    public event Action<string>? Said;
    public event Action<string>? Ended;

    public void Start() => _loop.Start();

    public void Stop()
    {
        _loop.Stop();
        _onStop?.Invoke();
    }

    /// <summary>The state word for a loop status line, for a client that wants to colour it.</summary>
    public static string StateOf(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return string.Empty;
        }

        if (status.StartsWith("Listening", StringComparison.OrdinalIgnoreCase) || status.StartsWith("Microphone muted", StringComparison.OrdinalIgnoreCase))
        {
            return "listening";
        }

        if (status.StartsWith("Hearing", StringComparison.OrdinalIgnoreCase))
        {
            return "hearing";
        }

        if (status.StartsWith("Thinking", StringComparison.OrdinalIgnoreCase))
        {
            return "thinking";
        }

        if (status.StartsWith("Speaking", StringComparison.OrdinalIgnoreCase))
        {
            return "speaking";
        }

        return status.StartsWith("Starting", StringComparison.OrdinalIgnoreCase) ? "starting" : string.Empty;
    }
}

/// <summary>
/// Live voice talking to a chat's own model: a <see cref="LiveVoiceSession"/> over the phone's audio,
/// its turns going to the chat through <see cref="RemoteChatLiveVoiceChat"/>.
/// </summary>
public sealed class ChatLiveConversation : IRemoteLiveConversation
{
    private readonly LiveVoiceSession _session;
    private readonly CancellationTokenSource _stop = new();
    private int _stopped;

    public ChatLiveConversation(LiveVoiceSession session, RemoteChatLiveVoiceChat chat)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        ArgumentNullException.ThrowIfNull(chat);
        chat.Session = session;
        chat.Heard += text => Heard?.Invoke(text);
        chat.Said += text =>
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                Said?.Invoke(text);
            }
        };
        _session.StateChanged += (state, detail) => StatusChanged?.Invoke(WordFor(state), detail);
        _session.Transcript += text => Partial?.Invoke(text);
        _session.Failed += reason => Ended?.Invoke(reason);
    }

    public event Action<string, string>? StatusChanged;
    public event Action<string>? Partial;
    public event Action<string>? Heard;
    public event Action<string>? Said;
    public event Action<string>? Ended;

    public void Start()
    {
        AutomatonDebug.Log("ChatLiveConversation.Start: starting the live session");
        _ = Task.Run(async () =>
        {
            try
            {
                await _session.StartAsync(_stop.Token).ConfigureAwait(false);
                AutomatonDebug.Log("ChatLiveConversation.Start: on");
            }
            catch (Exception ex) when (_stop.IsCancellationRequested)
            {
                AutomatonDebug.Log($"ChatLiveConversation.Start: stopped while starting ({ex.GetType().Name})");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"ChatLiveConversation.Start: could not start: {ex.GetType().Name}: {ex.Message}");
                Ended?.Invoke($"could not start: {ex.Message}");
            }
        });
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        AutomatonDebug.Log("ChatLiveConversation.Stop: closing the live session");
        _stop.Cancel();
        _ = Task.Run(async () =>
        {
            try
            {
                await _session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"ChatLiveConversation.Stop: closing failed: {ex.Message}");
            }
        });
    }

    private static string WordFor(LiveVoiceState state) => state switch
    {
        LiveVoiceState.Starting => "starting",
        LiveVoiceState.Listening => "listening",
        LiveVoiceState.UserSpeaking => "hearing",
        LiveVoiceState.Thinking => "thinking",
        LiveVoiceState.Speaking => "speaking",
        _ => state.ToString().ToLowerInvariant()
    };
}
