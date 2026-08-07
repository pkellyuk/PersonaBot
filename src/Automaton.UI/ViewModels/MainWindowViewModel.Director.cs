using System;
using Avalonia.Threading;
using Automaton.AI.Director;
using Automaton.Core.Services;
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
    private DirectorVoiceLoop? _directorVoiceLoop;
    private bool _isDirectorActive;
    private TtsModeType _ttsModeBeforeDirector = TtsModeType.Off;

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

            // Keep the roster's toggle in step whether it was flipped from the view or
            // from anywhere else.
            if (DirectorViewModel != null)
            {
                DirectorViewModel.IsDirectorActive = value;
            }
        }
    }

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

            if (DirectorViewModel != null)
            {
                DirectorViewModel.DirectorStatusText = value;
            }
        }
    }

    private void ToggleDirector()
    {
        AutomatonDebug.Log($"[MainWindowViewModel] ToggleDirector - entry, active={IsDirectorActive}");

        var loop = EnsureDirectorVoiceLoop();
        if (loop == null)
        {
            AutomatonDebug.LogWarning("[MainWindowViewModel] ToggleDirector - exit, Director is unavailable");
            DirectorStatusText = "Director unavailable";
            return;
        }

        if (loop.IsActive)
        {
            loop.Stop();

            // Give chat TTS back whatever it was set to.
            TtsMode = _ttsModeBeforeDirector;
            OnPropertyChanged(nameof(IsTtsEnabled));
            OnPropertyChanged(nameof(IsTtsSummaryModeEnabled));
            OnPropertyChanged(nameof(IsTtsRawModeEnabled));

            AutomatonDebug.Log("[MainWindowViewModel] ToggleDirector - exit, stopped");
            return;
        }

        // Silence chat TTS for the duration. The Director speaks constantly; a chat
        // summary talking over it would be unintelligible and would also confuse the
        // barge-in detector.
        _ttsModeBeforeDirector = TtsMode;
        TtsMode = TtsModeType.Off;
        _textToSpeechService?.Stop();
        OnPropertyChanged(nameof(IsTtsEnabled));
        OnPropertyChanged(nameof(IsTtsSummaryModeEnabled));
        OnPropertyChanged(nameof(IsTtsRawModeEnabled));

        loop.Start();

        AutomatonDebug.Log("[MainWindowViewModel] ToggleDirector - exit, started");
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
            var conversation = _serviceProvider.GetRequiredService<DirectorConversationService>();

            // Shares the speaker with chat TTS deliberately: one synthesiser, so a
            // stray chat utterance and a Director utterance queue instead of overlap.
            var loop = new DirectorVoiceLoop(conversation, _halfDuplexSpeaker, MicrophoneArbiter.Instance);

            loop.ActiveChanged += active => Dispatcher.UIThread.Post(() =>
            {
                IsDirectorActive = active;
                if (!active)
                {
                    DirectorStatusText = string.Empty;
                }
            });

            loop.StatusChanged += status => Dispatcher.UIThread.Post(() => DirectorStatusText = status);

            loop.Heard += text => AutomatonDebug.Log($"[Director] Heard: {text}");
            loop.Said += text => AutomatonDebug.Log($"[Director] Said: {text}");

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
}
