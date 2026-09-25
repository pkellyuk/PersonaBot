using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // SPEECH AND DIALOG METHODS
    // ============================================================================

        private void ToggleVoiceRecognition()
        {
            // The Voice Director takes the microphone when it is switched on, which
            // revokes this lease. Re-acquire on demand rather than assuming the one
            // taken at startup is still ours.
            if (_voiceRecognitionService is not { IsValid: true })
            {
                _voiceRecognitionService = AcquireComposerMicrophone();
            }

            if (_voiceRecognitionService == null)
            {
                AutomatonDebug.LogWarning(
                    $"[MainWindowViewModel] Dictation unavailable - microphone held by {MicrophoneArbiter.Instance.CurrentOwner}");
                return;
            }

            _voiceRecognitionService.Toggle();
        }

        private void RaiseQuestionDialogStateChanged()
        {
            OnPropertyChanged(nameof(QuestionDialogOptions));
            OnPropertyChanged(nameof(HasQuestionDialogOptions));
            OnPropertyChanged(nameof(ShowQuestionSingleSelect));
            OnPropertyChanged(nameof(ShowQuestionMultiSelect));
            OnPropertyChanged(nameof(IsQuestionSubmitEnabled));
        }

        private void OnQuestionDialogOptionPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(QuestionDialogOptionViewModel.IsSelected))
            {
                OnPropertyChanged(nameof(IsQuestionSubmitEnabled));
            }
        }

        /// <summary>
        /// Raises the clear-chat confirmation and waits for the answer. Modelled on the
        /// delete-thread confirmation rather than the question dialog: this is the app asking
        /// a fixed yes/no, not the model asking something open-ended, so it wants two buttons
        /// and no free-text box.
        /// </summary>
        private Task<bool> ConfirmClearChatAsync(string threadName, int messageCount)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Enter {nameof(ConfirmClearChatAsync)} - thread={threadName}, messages={messageCount}");

            // A confirmation already on screen is answered as a decline, so an unanswered one
            // can never leave a caller waiting for ever.
            _pendingClearChatConfirmation?.TrySetResult(false);

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingClearChatConfirmation = completion;

            ClearChatConfirmThreadName = string.IsNullOrWhiteSpace(threadName) ? "this chat" : threadName;
            ClearChatConfirmDetail = messageCount > 0
                ? $"Its {messageCount} message(s) are archived and can be found later with remember, but this chat starts empty."
                : "This chat is already empty.";
            ShowClearChatConfirm = true;

            return completion.Task;
        }

        /// <summary>
        /// Answers the clear-chat confirmation. Called from both shells' code-behind, the same
        /// way the delete-thread confirmation is answered.
        /// </summary>
        public void ResolveClearChatConfirmation(bool confirmed)
        {
            var pending = _pendingClearChatConfirmation;
            _pendingClearChatConfirmation = null;

            AutomatonDebug.Log($"[MainWindowViewModel] {nameof(ResolveClearChatConfirmation)} - confirmed={confirmed}, hadPending={pending != null}");

            ShowClearChatConfirm = false;
            ClearChatConfirmThreadName = string.Empty;
            ClearChatConfirmDetail = string.Empty;

            pending?.TrySetResult(confirmed);
        }

        private void ResolvePendingPermission(bool granted, bool fullPermission)
        {
            var pending = _pendingPermissionRequest;
            _pendingPermissionRequest = null;
            AutomatonDebug.Log($"[MainWindowViewModel] Resolving permission request: granted={granted}, fullPermission={fullPermission}, hadPending={pending != null}");

            if (fullPermission)
            {
                _fullPermissionMode = true;
                PersistFullPermissionMode();
                OnPropertyChanged(nameof(IsFullPermissionMode));
                OnPropertyChanged(nameof(PermissionModeLabel));
            }

            ShowPermissionDialog = false;
            PermissionDialogTitle = "Permission Request";
            PermissionDialogMessage = string.Empty;
            PermissionDialogDetails = string.Empty;

            pending?.TrySetResult(granted);
        }

        public void ApprovePendingPermissionAndEnableFullMode()
        {
            ResolvePendingPermission(granted: true, fullPermission: true);
        }

        public void DenyPendingPermission()
        {
            ResolvePendingPermission(granted: false, fullPermission: false);
        }

        public void ApprovePendingPermission()
        {
            ResolvePendingPermission(granted: true, fullPermission: false);
        }

        private static string BuildPermissionMessage(PermissionRequest request)
        {
            if (request.Metadata.TryGetValue("filePath", out var filePath))
            {
                return $"{request.Permission} access requested for {filePath}";
            }

            if (request.Metadata.TryGetValue("directory", out var directory))
            {
                return $"{request.Permission} access requested for directory {directory}";
            }

            if (request.Metadata.TryGetValue("workdir", out var workdir))
            {
                return $"{request.Permission} access requested in {workdir}";
            }

            if (request.Metadata.TryGetValue("host", out var host))
            {
                return $"{request.Permission} access requested for host {host}";
            }

            if (request.Metadata.TryGetValue("uri", out var uri))
            {
                return $"{request.Permission} access requested for {uri}";
            }

            // Desktop control gets its own wording. This dialog is the only thing
            // standing between the model and the real mouse and keyboard, so it has to
            // say that plainly rather than leaving the generic phrasing to imply that
            // some file or host is being read.
            if (string.Equals(request.Permission, "computer_use", StringComparison.Ordinal))
            {
                var reason = request.Metadata.TryGetValue("reason", out var why) && why is not null
                    ? why.ToString()
                    : "no reason given";

                var chord = request.Metadata.TryGetValue("killChord", out var kill) && kill is not null
                    ? kill.ToString()
                    : "the kill chord";

                return
                    $"The assistant is asking to take control of your mouse and keyboard.\n\n" +
                    $"Reason: {reason}\n\n" +
                    $"While it has control it can click, type and drag anywhere on your desktop. " +
                    $"Press {chord} at any time to revoke it immediately.";
            }

            return $"{request.Permission} access has been requested.";
        }

        private string CleanTextForSpeech(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            // Remove code blocks
            var result = System.Text.RegularExpressions.Regex.Replace(
                text,
                @"```[\s\S]*?```",
                " [code block] ");

            // Remove inline code
            result = System.Text.RegularExpressions.Regex.Replace(
                result,
                @"`[^`]+`",
                " ");

            // Remove markdown headers
            result = System.Text.RegularExpressions.Regex.Replace(
                result,
                @"^#+\s*",
                "");

            // Remove bold/italic markers
            result = result.Replace("**", "").Replace("*", "");

            // Remove links, keeping text
            result = System.Text.RegularExpressions.Regex.Replace(
                result,
                @"\[([^\]]+)\]\([^\)]+\)",
                "$1");

            // Remove extra whitespace
            result = System.Text.RegularExpressions.Regex.Replace(result, @"\s+", " ");

            return result.Trim();
        }

        private async Task SpeakAssistantResponseAsync(ChatSessionState session)
        {
            if (_textToSpeechService == null)
            {
                AutomatonDebug.Log("[TTS] Service is null - skipping");
                return;
            }

            if (TtsMode == TtsModeType.Off)
            {
                AutomatonDebug.Log($"[TTS] Mode is Off - skipping");
                return;
            }

            if (IsLiveVoiceSpeaking(session))
            {
                AutomatonDebug.Log("[TTS] Live voice is already speaking this chat's replies - skipping");
                return;
            }

            try
            {
                if (TtsMode == TtsModeType.Summary)
                {
                    // In summary mode, generate and speak a brief conversational summary
                    AutomatonDebug.Log($"[TTS] Summary mode - generating conversational summary");
                    await GenerateAndSpeakSummaryAsync();
                }
                else if (TtsMode == TtsModeType.Raw)
                {
                    // In raw mode, speak the last assistant message
                    var lastAssistantMessage = session.Messages.LastOrDefault(m => m.Role?.ToLowerInvariant() == "assistant");
                    if (lastAssistantMessage != null && !string.IsNullOrWhiteSpace(lastAssistantMessage.Content))
                    {
                        // Clean up markdown and code blocks for better speech
                        var textToSpeak = CleanTextForSpeech(lastAssistantMessage.Content);
                        AutomatonDebug.Log($"[TTS] Raw mode - text length: {textToSpeak?.Length ?? 0}");
                        if (!string.IsNullOrWhiteSpace(textToSpeak))
                        {
                            await SpeakWithTtsAsync(textToSpeak);
                        }
                    }
                    else
                    {
                        AutomatonDebug.Log("[TTS] No assistant message found to speak");
                    }
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[TTS] Error speaking assistant response: {ex.Message}");
            }
        }

        private async Task SpeakWithTtsAsync(string text)
        {
            if (_textToSpeechService == null || !IsTtsEnabled || string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            // The Director listening on live voice: speak through it, queued behind whatever it
            // is saying, so the speakers stay the one stream its echo cancellation knows about.
            if (_directorVoiceLoop != null && _directorVoiceLoop.TrySpeakLive(text))
            {
                AutomatonDebug.Log($"[TTS] Spoken through the Director's live voice ({text.Length} chars)");
                return;
            }

            try
            {
                IsTtsSpeaking = true;

                // Through the half-duplex speaker, so the microphone is closed for the
                // duration and the app does not dictate its own voice back into the
                // composer. Falls back to speaking directly if the speaker could not
                // be built.
                if (_halfDuplexSpeaker != null)
                {
                    await _halfDuplexSpeaker.SpeakAsync(text);
                }
                else
                {
                    await _textToSpeechService.SpeakAsync(text);
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[TTS] Error speaking: {ex.Message}");
                IsTtsSpeaking = false;
            }
        }

        private void OnTextToSpeechChanged(object? sender, EventArgs e)
        {
            // Re-initialize TTS service when settings change
            if (_settingsService != null)
            {
                var settings = _settingsService.LoadSettings();
                InitializeTextToSpeechService(settings);
            }
        }

}
