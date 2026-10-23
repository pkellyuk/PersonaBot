using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;

namespace Automaton.UI.Services.LiveVoice;

/// <summary>
/// A chat on this device as a phone's live voice sees it (XADVPS.md §0f): each spoken turn is sent
/// to the chat by its id - through the same path a phone's typed message takes, so the desk sees it
/// run - and the reply's text streams into the <see cref="LiveVoiceSession"/>, which speaks it and
/// lets it be talked over. Unlike the desktop's own live voice, it does not need the chat open.
/// </summary>
public sealed class RemoteChatLiveVoiceChat : ILiveVoiceChat
{
    /// <summary>How long a turn waits for a stopped reply to wind down before it is sent anyway.</summary>
    private const int WindDownMs = 8000;

    private readonly string _chatId;
    private readonly Func<string, string, Action<string>, CancellationToken, Task<bool>> _send;
    private readonly object _gate = new();
    private CancellationTokenSource? _reply;
    private volatile bool _replying;

    /// <param name="chatId">The chat (its thread id, or state id).</param>
    /// <param name="send">
    /// Sends one turn: the chat, the words, where the reply's text goes as it streams, and its stop.
    /// True when the turn ran.
    /// </param>
    public RemoteChatLiveVoiceChat(string chatId, Func<string, string, Action<string>, CancellationToken, Task<bool>> send)
    {
        if (string.IsNullOrWhiteSpace(chatId))
        {
            throw new ArgumentException("A chat is required.", nameof(chatId));
        }

        _chatId = chatId;
        _send = send ?? throw new ArgumentNullException(nameof(send));
    }

    /// <summary>The session that speaks the replies; set once it is made (it needs this chat to be made).</summary>
    public LiveVoiceSession? Session { get; set; }

    /// <summary>What the person said, as it went to the chat.</summary>
    public event Action<string>? Heard;

    /// <summary>A reply, whole, once it has finished (or been stopped).</summary>
    public event Action<string>? Said;

    public bool IsReplying => _replying;

    public async Task SendUserTurnAsync(string text, string? heardBeforeInterruption)
    {
        var turn = LiveVoiceSession.WithInterruptionNote(text, heardBeforeInterruption);
        AutomatonDebug.Log($"[LIVEVOICE] RemoteChatLiveVoiceChat.SendUserTurnAsync: Entry - chat={_chatId}, {turn.Length} chars");

        // A reply that was just talked over needs a moment to wind down before the chat takes the next turn.
        for (var waited = 0; _replying && waited < WindDownMs; waited += 100)
        {
            await Task.Delay(100).ConfigureAwait(false);
        }

        var stop = new CancellationTokenSource();
        lock (_gate)
        {
            _reply?.Dispose();
            _reply = stop;
        }

        _replying = true;
        Heard?.Invoke(text);

        // Returns once the turn is on its way: the session's worker waits on this.
        _ = Task.Run(async () =>
        {
            var reply = new StringBuilder();
            try
            {
                var ran = await _send(_chatId, turn, delta =>
                {
                    reply.Append(delta);
                    Session?.OnReplyText(delta);
                }, stop.Token).ConfigureAwait(false);
                AutomatonDebug.Log($"[LIVEVOICE] RemoteChatLiveVoiceChat: turn finished - ran={ran}, {reply.Length} chars of reply");
            }
            catch (OperationCanceledException)
            {
                AutomatonDebug.Log("[LIVEVOICE] RemoteChatLiveVoiceChat: the reply was stopped");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[LIVEVOICE] RemoteChatLiveVoiceChat: the turn failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _replying = false;
                Session?.OnReplyFinished();
                Said?.Invoke(reply.ToString());
            }
        });

        AutomatonDebug.Log("[LIVEVOICE] RemoteChatLiveVoiceChat.SendUserTurnAsync: Exit - sent");
    }

    public void StopReply()
    {
        CancellationTokenSource? reply;
        lock (_gate)
        {
            reply = _reply;
        }

        if (reply == null || !_replying)
        {
            return;
        }

        AutomatonDebug.Log($"[LIVEVOICE] RemoteChatLiveVoiceChat.StopReply: stopping the reply in {_chatId}");
        try
        {
            reply.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Finished as it was stopped.
        }
    }
}
