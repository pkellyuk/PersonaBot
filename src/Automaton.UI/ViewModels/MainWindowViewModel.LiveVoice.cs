using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Automaton.UI.Services.LiveVoice;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The Live button in a chat (LIVEVOICE.md §5): a live voice conversation through the chat that is
/// open. What the person says is sent as their message, the reply is spoken as it streams, and
/// talking over it interrupts it. Ends when switched off, or when another chat is opened.
/// </summary>
public partial class MainWindowViewModel
{
    private LiveVoiceSession? _liveVoice;
    private ChatSessionState? _liveVoiceChat;
    private MicrophoneLease? _liveVoiceMicrophone;
    private CancellationTokenSource? _liveVoiceStartCts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveVoiceToolTip))]
    private bool _isLiveVoiceOn;

    [ObservableProperty]
    private bool _isLiveVoiceStarting;

    [ObservableProperty]
    private string _liveVoiceStatus = string.Empty;

    /// <summary>What the person is saying, as it streams in.</summary>
    [ObservableProperty]
    private string _liveVoiceTranscript = string.Empty;

    public string LiveVoiceToolTip => IsLiveVoiceOn
        ? "Live voice is on: just talk, and talk over Automaton to interrupt it. Click to end."
        : "Live voice: talk with Automaton hands-free, and interrupt it any time";

    [RelayCommand]
    private async Task ToggleLiveVoice()
    {
        if (IsLiveVoiceOn || IsLiveVoiceStarting)
        {
            await StopLiveVoiceAsync("switched off");
            return;
        }

        await StartLiveVoiceAsync();
    }

    private async Task StartLiveVoiceAsync()
    {
        var session = _currentChatSession;
        AutomatonDebug.Log($"[LIVEVOICE] StartLiveVoiceAsync: Entry - chat {session?.Key}");
        if (session == null)
        {
            LiveVoiceStatus = "Open a chat first.";
            return;
        }

        var config = _serviceProvider?.GetService<IConfigService>()?.LoadOrCreateConfig().LiveVoice ?? new LiveVoiceConfig();

        // The Director's voice holds the speakers and microphone too; one live conversation at a time.
        if (IsDirectorActive && _directorVoiceLoop != null)
        {
            AutomatonDebug.Log("[LIVEVOICE] StartLiveVoiceAsync: the Director's voice is on; switching it off first");
            StopDirectorVoice(_directorVoiceLoop);
        }

        // Live voice records through its own echo-cancelled stream: dictation and the Director let go.
        if (IsVoiceListening)
        {
            ToggleVoiceRecognitionCommand.Execute(null);
        }

        _liveVoiceMicrophone = MicrophoneArbiter.Instance.Preempt(MicrophoneOwner.LiveVoice);
        _liveVoiceChat = session;
        var startCts = new CancellationTokenSource();
        _liveVoiceStartCts = startCts;
        IsLiveVoiceStarting = true;
        LiveVoiceStatus = "Starting live voice…";
        var live = new LiveVoiceSession(config, new LiveVoiceChat(this, session));
        live.StateChanged += (state, detail) => Dispatcher.UIThread.Post(() =>
        {
            LiveVoiceStatus = detail;
            if (state == LiveVoiceState.Listening)
            {
                LiveVoiceTranscript = string.Empty;
            }
        });
        live.Transcript += text => Dispatcher.UIThread.Post(() => LiveVoiceTranscript = text);
        live.Failed += reason => Dispatcher.UIThread.Post(() => _ = StopLiveVoiceAsync(reason));
        _liveVoice = live;

        try
        {
            await Task.Run(() => live.StartAsync(startCts.Token));
        }
        catch (Exception ex) when (startCts.IsCancellationRequested)
        {
            // Switched off (or the Director took over) while the servers were starting: the stop
            // has already tidied up; only this session is left to close.
            AutomatonDebug.Log($"[LIVEVOICE] StartLiveVoiceAsync: Exit - stopped while starting ({ex.GetType().Name})");
            await live.DisposeAsync();
            return;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[LIVEVOICE] StartLiveVoiceAsync: failed {ex.GetType().Name}: {ex.Message}");
            await StopLiveVoiceAsync($"could not start: {ex.Message}");
            return;
        }

        if (startCts.IsCancellationRequested || !ReferenceEquals(_liveVoice, live))
        {
            AutomatonDebug.Log("[LIVEVOICE] StartLiveVoiceAsync: Exit - stopped as it finished starting; closing it");
            await live.DisposeAsync();
            return;
        }

        IsLiveVoiceStarting = false;
        IsLiveVoiceOn = true;
        AutomatonDebug.Log("[LIVEVOICE] StartLiveVoiceAsync: Exit - on");
    }

    private async Task StopLiveVoiceAsync(string why)
    {
        AutomatonDebug.Log($"[LIVEVOICE] StopLiveVoiceAsync: {why} (on={IsLiveVoiceOn}, starting={IsLiveVoiceStarting})");
        var wasOn = IsLiveVoiceOn;
        var live = _liveVoice;
        _liveVoice = null;
        _liveVoiceChat = null;

        // A start still in progress is cancelled; it closes its own session when it notices, so
        // it is not disposed here while StartAsync is still using it.
        _liveVoiceStartCts?.Cancel();
        _liveVoiceStartCts = null;
        IsLiveVoiceStarting = false;
        IsLiveVoiceOn = false;
        LiveVoiceTranscript = string.Empty;
        LiveVoiceStatus = why.StartsWith("could not", StringComparison.Ordinal) ? $"Live voice {why}" : string.Empty;
        if (live != null && wasOn)
        {
            await live.DisposeAsync();
        }

        _liveVoiceMicrophone?.Release();
        _liveVoiceMicrophone = null;
    }

    /// <summary>Ends the chat's live voice, then runs <paramref name="next"/> on the UI thread.</summary>
    private async Task StopLiveVoiceThenAsync(string why, Action next)
    {
        await StopLiveVoiceAsync(why);
        Dispatcher.UIThread.Post(next);
    }

    /// <summary>
    /// A phone is going live with the Director (LIVEVOICE.md §10i). One live conversation at a
    /// time: this PC's own Director voice and the chat's Live button end, as they end each other.
    /// </summary>
    public void OnRemoteLiveVoiceStarting()
    {
        AutomatonDebug.Log($"[LIVEVOICE] OnRemoteLiveVoiceStarting: chat live={IsLiveVoiceOn || IsLiveVoiceStarting}, director voice={IsDirectorActive}");
        if (IsLiveVoiceOn || IsLiveVoiceStarting)
        {
            _ = StopLiveVoiceAsync("the phone went live with the Director");
        }

        if (IsDirectorActive && _directorVoiceLoop != null)
        {
            StopDirectorVoice(_directorVoiceLoop);
        }
    }

    /// <summary>A streamed piece of a reply, from either send path.</summary>
    private void OnLiveVoiceReplyText(ChatSessionState session, string delta)
    {
        if (_liveVoice != null && ReferenceEquals(session, _liveVoiceChat))
        {
            _liveVoice.OnReplyText(delta);
        }
    }

    /// <summary>A chat stopped processing: its reply is complete (or was stopped).</summary>
    private void OnLiveVoiceReplyFinished(ChatSessionState session)
    {
        if (_liveVoice != null && ReferenceEquals(session, _liveVoiceChat))
        {
            _liveVoice.OnReplyFinished();
        }
    }

    /// <summary>Opening another chat ends live voice: it talks through one chat at a time.</summary>
    private void OnLiveVoiceChatSwitched(ChatSessionState? next)
    {
        if (_liveVoice != null && !ReferenceEquals(next, _liveVoiceChat))
        {
            _ = StopLiveVoiceAsync("another chat was opened");
        }
    }

    /// <summary>Whether replies in <paramref name="session"/> are already being spoken by live voice.</summary>
    private bool IsLiveVoiceSpeaking(ChatSessionState session) =>
        _liveVoice != null && ReferenceEquals(session, _liveVoiceChat);

    /// <summary>The chat as live voice sees it: send as the user, stop the reply, and whether one is running.</summary>
    private sealed class LiveVoiceChat : ILiveVoiceChat
    {
        private readonly MainWindowViewModel _owner;
        private readonly ChatSessionState _session;

        public LiveVoiceChat(MainWindowViewModel owner, ChatSessionState session)
        {
            _owner = owner;
            _session = session;
        }

        public bool IsReplying => _session.IsProcessing;

        public async Task SendUserTurnAsync(string text, string? heardBeforeInterruption)
        {
            text = LiveVoiceSession.WithInterruptionNote(text, heardBeforeInterruption);

            // A reply that was just stopped needs a moment to wind down before the chat takes
            // the next message.
            for (var waited = 0; _session.IsProcessing && waited < 8000; waited += 100)
            {
                await Task.Delay(100);
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_owner._currentChatSession, _session))
                {
                    AutomatonDebug.LogWarning("[LIVEVOICE] SendUserTurnAsync: the chat is no longer open; not sending");
                    return;
                }

                _owner.InputText = text;
                if (!_owner.CanSend)
                {
                    AutomatonDebug.LogWarning("[LIVEVOICE] SendUserTurnAsync: the chat cannot send right now; the words are left in the box");
                    return;
                }

                AutomatonDebug.Log($"[LIVEVOICE] SendUserTurnAsync: sending {text.Length} chars");
                _owner.SendMessageCommand.Execute(null);
            });
        }

        public void StopReply()
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_owner._currentChatSession, _session) && _owner.CanStopGeneration)
                {
                    AutomatonDebug.Log("[LIVEVOICE] StopReply: stopping the reply (cooperative)");
                    _owner.StopGenerationCommand.Execute(null);
                }
            });
        }
    }
}
