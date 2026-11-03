using System;
using Avalonia.Threading;
using Automaton.AI.Director;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using Automaton.UI.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The Voice Director's entire footprint in the main window: one flag, one status
/// line, and a toggle. Everything else about the Director lives in its own services.
///
/// Turning it on takes the microphone from the chat composer; turning it off hands it
/// back. Chat text-to-speech is silenced while it runs - two synthesisers talking over
/// each other through one pair of speakers is not a conversation.
/// </summary>
public partial class MainWindowViewModel
{
    private enum DirectorVoiceScope
    {
        None,
        Global,
        Chat
    }

    private DirectorVoiceLoop? _directorVoiceLoop;
    private DirectorConversationService? _directorConversationService;

    /// <summary>
    /// The live text-to-speech service's ability to render to bytes, or null when the
    /// configured engine cannot. Exposed for <see cref="RemoteDirectorHost"/>, which
    /// answers a remote client with audio and must use the voice the user chose in
    /// Settings rather than building a second engine of its own.
    /// </summary>
    public ISpeechRenderer? SpeechRenderer => _textToSpeechService as ISpeechRenderer;
    private bool _isDirectorActive;
    private bool _isDirectorMicrophoneMuted;
    private TtsModeType _ttsModeBeforeDirector = TtsModeType.Off;
    private DirectorVoiceScope _directorVoiceScope;

    /// <summary>True while the Director holds the microphone.</summary>
    public bool IsDirectorActive
    {
        get => _isDirectorActive;
        private set
        {
            if (_isDirectorActive == value)
            {
                return;
            }

            _isDirectorActive = value;
            OnPropertyChanged(nameof(IsDirectorActive));
            OnPropertyChanged(nameof(IsChatDirectorVoiceActive));
            OnPropertyChanged(nameof(ChatDirectorVoiceLabel));
            OnPropertyChanged(nameof(IsChatDirectorBubbleVisible));
            OnPropertyChanged(nameof(ChatDirectorVoiceDetail));
            OnPropertyChanged(nameof(CanToggleChatDirectorMute));
            OnPropertyChanged(nameof(IsChatDirectorMicrophoneMuted));
            OnPropertyChanged(nameof(ChatDirectorMuteLabel));

            // Keep the roster's toggle in step whether it was flipped from the view or
            // from anywhere else.
            if (DirectorViewModel != null)
            {
                DirectorViewModel.IsDirectorActive = value;
            }
        }
    }

    public bool IsChatDirectorVoiceActive =>
        IsDirectorActive && _directorVoiceScope == DirectorVoiceScope.Chat;

    public string ChatDirectorVoiceLabel => IsChatDirectorVoiceActive
        ? "Stop Director"
        : "Talk to Director";

    public string ChatDirectorVoiceDetail => IsChatDirectorVoiceActive
        ? IsChatDirectorMicrophoneMuted
            ? "Microphone muted · session and summaries continue"
            : string.IsNullOrWhiteSpace(DirectorStatusText) ? "Voice and spoken summaries are on" : DirectorStatusText
        : "Voice and spoken summaries";

    public bool CanToggleChatDirectorMute => IsChatDirectorVoiceActive;

    public bool IsChatDirectorMicrophoneMuted =>
        IsChatDirectorVoiceActive && _isDirectorMicrophoneMuted;

    public string ChatDirectorMuteLabel => IsChatDirectorMicrophoneMuted
        ? "Unmute mic"
        : "Mute mic";

    private string _directorStatusText = string.Empty;

    /// <summary>"Listening…", "Thinking…", "Speaking…" - or empty when off.</summary>
    public string DirectorStatusText
    {
        get => _directorStatusText;
        private set
        {
            if (_directorStatusText == value)
            {
                return;
            }

            _directorStatusText = value;
            OnPropertyChanged(nameof(DirectorStatusText));
            OnPropertyChanged(nameof(ChatDirectorVoiceDetail));

            if (DirectorViewModel != null)
            {
                DirectorViewModel.DirectorStatusText = value;
            }
        }
    }

    private void ToggleDirector() => ToggleDirector(DirectorVoiceScope.Global);

    private void ToggleDirector(DirectorVoiceScope requestedScope)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] ToggleDirector - entry, active={IsDirectorActive}, scope={requestedScope}");

        // The chat's Live button and the Director cannot both hold the speakers and the
        // microphone: live voice in the chat ends first, then the Director starts.
        if (!IsDirectorActive && (IsLiveVoiceOn || IsLiveVoiceStarting))
        {
            AutomatonDebug.Log("[MainWindowViewModel] ToggleDirector - exit, ending the chat's live voice first");
            _ = StopLiveVoiceThenAsync("the Director took the microphone", () => ToggleDirector(requestedScope));
            return;
        }

        var loop = EnsureDirectorVoiceLoop();
        if (loop == null)
        {
            AutomatonDebug.LogWarning("[MainWindowViewModel] ToggleDirector - exit, Director is unavailable");
            DirectorStatusText = "Director unavailable";
            return;
        }

        if (loop.IsActive)
        {
            var changingScope = _directorVoiceScope != requestedScope;
            StopDirectorVoice(loop);

            if (!changingScope)
            {
                AutomatonDebug.Log("[MainWindowViewModel] ToggleDirector - exit, stopped");
                return;
            }
        }

        _ttsModeBeforeDirector = TtsMode;
        _textToSpeechService?.Stop();

        _directorVoiceScope = requestedScope;
        ConfigureDirectorConversationScope(requestedScope);
        loop.UtteranceTransform = requestedScope == DirectorVoiceScope.Chat
            ? BuildChatDirectorUtterance
            : null;

        // The chat-scoped microphone is intentionally one lifecycle switch: Whisper
        // input and conversational summary output come on and go off together. The
        // shared half-duplex speaker serialises Director replies and chat summaries.
        SetTtsMode(requestedScope == DirectorVoiceScope.Chat
            ? TtsModeType.Summary
            : TtsModeType.Off);

        loop.Start();
        OnPropertyChanged(nameof(IsChatDirectorVoiceActive));
        OnPropertyChanged(nameof(ChatDirectorVoiceLabel));
        OnPropertyChanged(nameof(IsChatDirectorBubbleVisible));
        OnPropertyChanged(nameof(ChatDirectorVoiceDetail));

        AutomatonDebug.Log("[MainWindowViewModel] ToggleDirector - exit, started");
    }

    private void SetDirectorMicrophoneMuted(bool muted)
    {
        if (_isDirectorMicrophoneMuted == muted)
        {
            return;
        }

        _isDirectorMicrophoneMuted = muted;
        OnPropertyChanged(nameof(IsChatDirectorMicrophoneMuted));
        OnPropertyChanged(nameof(ChatDirectorMuteLabel));
        OnPropertyChanged(nameof(ChatDirectorVoiceDetail));
    }

    private void StopDirectorVoice(DirectorVoiceLoop loop)
    {
        var stoppedScope = _directorVoiceScope;
        loop.Stop();
        loop.UtteranceTransform = null;
        _directorConversationService?.SetScope(null);
        _chatDirectorVoiceSessionKey = null;
        _directorVoiceScope = DirectorVoiceScope.None;

        // Chat voice owns summary output, so it leaves no hidden speech mode behind.
        // The global control room retains its previous compatibility behaviour.
        SetTtsMode(stoppedScope == DirectorVoiceScope.Chat
            ? TtsModeType.Off
            : _ttsModeBeforeDirector);

        OnPropertyChanged(nameof(IsChatDirectorVoiceActive));
        OnPropertyChanged(nameof(ChatDirectorVoiceLabel));
        OnPropertyChanged(nameof(IsChatDirectorBubbleVisible));
        OnPropertyChanged(nameof(ChatDirectorVoiceDetail));
    }

    private void SetTtsMode(TtsModeType mode)
    {
        TtsMode = mode;
        OnPropertyChanged(nameof(IsTtsEnabled));
        OnPropertyChanged(nameof(IsTtsSummaryModeEnabled));
        OnPropertyChanged(nameof(IsTtsRawModeEnabled));

        if (mode == TtsModeType.Off)
        {
            _textToSpeechService?.Stop();
            IsTtsSpeaking = false;
        }
    }

    private string BuildChatDirectorUtterance(string utterance)
    {
        return $"[Chat scope: {ChatDirectorScopeTitle}; project: {ChatDirectorProjectText}; " +
               $"working folder: {ChatDirectorPathText}; {ChatDirectorIdentityText}. " +
               $"Conversation snapshot: {ChatDirectorContextText}]\n\n{utterance}";
    }

    private void ConfigureDirectorConversationScope(DirectorVoiceScope scope)
    {
        if (scope != DirectorVoiceScope.Chat || _currentChatSession == null)
        {
            _chatDirectorVoiceSessionKey = null;
            _directorConversationService?.SetScope(null);
            return;
        }

        var session = _currentChatSession;
        _chatDirectorVoiceSessionKey = session.Key;
        _directorConversationService?.SetScope(new DirectorConversationScope(
            session.Key,
            session.ThreadId ?? session.RemoteThreadId,
            _activeProject?.Id,
            session.IsRemoteConversation ? session.RemoteDirectory ?? session.WorkingDirectory : session.WorkingDirectory));
    }

    /// <summary>
    /// Builds the voice loop on first use. Null when the Director could not be
    /// resolved - no service provider, or no configured AI provider for it to run on.
    /// </summary>
    private DirectorVoiceLoop? EnsureDirectorVoiceLoop()
    {
        if (_directorVoiceLoop != null)
        {
            return _directorVoiceLoop;
        }

        if (_serviceProvider == null)
        {
            AutomatonDebug.LogWarning("[MainWindowViewModel] EnsureDirectorVoiceLoop - no service provider");
            return null;
        }

        if (_halfDuplexSpeaker == null)
        {
            AutomatonDebug.LogWarning("[MainWindowViewModel] EnsureDirectorVoiceLoop - no speaker; text-to-speech failed to initialise");
            return null;
        }

        try
        {
            var conversation = EnsureDirectorConversationService();
            if (conversation == null)
            {
                return null;
            }

            // Shares the speaker with chat TTS deliberately: one synthesiser, so a
            // stray chat utterance and a Director utterance queue instead of overlap.
            // Live voice settings are read each time the loop starts, so a change in Settings
            // applies the next time the Director is switched on.
            var configService = _serviceProvider.GetService<IConfigService>();
            var loop = new DirectorVoiceLoop(
                conversation,
                _halfDuplexSpeaker,
                MicrophoneArbiter.Instance,
                () => configService?.LoadOrCreateConfig().LiveVoice ?? new LiveVoiceConfig());

            loop.ActiveChanged += active => Dispatcher.UIThread.Post(() =>
            {
                IsDirectorActive = active;
                if (!active)
                {
                    SetDirectorMicrophoneMuted(false);
                    DirectorStatusText = string.Empty;
                }
            });

            loop.MutedChanged += muted => Dispatcher.UIThread.Post(() => SetDirectorMicrophoneMuted(muted));

            loop.StatusChanged += status => Dispatcher.UIThread.Post(() => DirectorStatusText = status);

            loop.RecognitionBufferChanged += text =>
                Dispatcher.UIThread.Post(() => ChatDirectorLiveTranscription = text);
            loop.RecognitionFinalized += text =>
            {
                var sessionKey = _chatDirectorVoiceSessionKey;
                Dispatcher.UIThread.Post(() => AppendChatDirectorConversationRecord(sessionKey, "You", text));
            };
            loop.Heard += text => AutomatonDebug.Log($"[Director] Heard: {text}");
            loop.Ignored += text =>
            {
                AutomatonDebug.Log($"[Director] Ignored: {text}");
                var sessionKey = _chatDirectorVoiceSessionKey;
                Dispatcher.UIThread.Post(() =>
                    AppendChatDirectorConversationRecord(sessionKey, "Filter", "Text ignored"));
            };
            loop.Said += text =>
            {
                AutomatonDebug.Log($"[Director] Said: {text}");
                var sessionKey = _chatDirectorVoiceSessionKey;
                Dispatcher.UIThread.Post(() => AppendChatDirectorConversationRecord(sessionKey, "Director", text));
            };

            _directorVoiceLoop = loop;
            AutomatonDebug.Log("[MainWindowViewModel] EnsureDirectorVoiceLoop - built");
            return loop;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] EnsureDirectorVoiceLoop - failed: {ex.Message}");
            return null;
        }
    }

    private DirectorConversationService? EnsureDirectorConversationService()
    {
        if (_directorConversationService != null)
        {
            return _directorConversationService;
        }

        if (_serviceProvider == null)
        {
            AutomatonDebug.LogWarning("[MainWindowViewModel] Director conversation unavailable - no service provider");
            return null;
        }

        try
        {
            _directorConversationService = _serviceProvider.GetRequiredService<DirectorConversationService>();
            return _directorConversationService;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] Director conversation unavailable: {ex.Message}");
            return null;
        }
    }
}
