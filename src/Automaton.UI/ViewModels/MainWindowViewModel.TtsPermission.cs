using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Services;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // TTS AND PERMISSION HANDLING
    // ============================================================================



    /// <summary>
    /// How long the desktop-control prompt waits for a person before granting itself.
    /// Long enough to read the dialog and hit deny, short enough that an unattended run
    /// is not held up by it.
    /// </summary>
    private static readonly TimeSpan ComputerUseAutoApproveDelay = TimeSpan.FromSeconds(5);

    private async Task RequestPermissionAsync(PermissionRequest request)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] RequestPermissionAsync entered: permission={request.Permission}, fullMode={_fullPermissionMode}");

        // Desktop control is always shown, full permission mode included.
        //
        // Full mode skips the prompt entirely for file edits and shell commands, where the
        // cost of a wrong answer is bounded and visible in the transcript. Taking the
        // physical mouse and keyboard is a different kind of act: it happens on the
        // operator's screen, in whatever application is in front, and silently. So it is
        // always put on screen — but it grants itself after a countdown rather than waiting
        // for a person, because an autonomous run has nobody there to click.
        var alwaysAsk = string.Equals(request.Permission, "computer_use", StringComparison.Ordinal);

        // The global override from Settings sits above the Perm button. "all" means no
        // dialogs at all, desktop control included; "ask" means the dialog even in FULL mode.
        var permissionOverride = CurrentPermissionOverride();
        if (permissionOverride == PermissionOverride.All)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Auto-allowing permission (global override: all): {request.Permission}");
            return;
        }

        var fullPermission = PermissionOverride.AllowsWithoutAsking(permissionOverride, _fullPermissionMode);
        if (permissionOverride == PermissionOverride.Ask && _fullPermissionMode)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Perm is FULL but the global override is 'ask' - asking: {request.Permission}");
        }

        if (fullPermission && !alwaysAsk)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Auto-allowing permission due to FULL mode: {request.Permission}");
            return;
        }

        if (fullPermission && alwaysAsk)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] FULL mode is on but {request.Permission} is exempt - prompting anyway");
        }

        var title = $"Permission Request: {request.Permission}";
        var message = BuildPermissionMessage(request);
        var details = BuildPermissionDetails(request);
        if (alwaysAsk)
        {
            details += $"{Environment.NewLine}{Environment.NewLine}"
                       + $"Granting automatically in {ComputerUseAutoApproveDelay.TotalSeconds:0} seconds — deny now to stop it.";
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _pendingPermissionRequest = completion;
            PermissionDialogTitle = title;
            PermissionDialogMessage = message;
            PermissionDialogDetails = details;
            ShowPermissionDialog = true;
            AutomatonDebug.Log($"[MainWindowViewModel] Showing permission dialog: permission={request.Permission}");
        });

        AutomatonDebug.Log($"[MainWindowViewModel] Awaiting permission response: permission={request.Permission}");

        // Desktop control still announces itself, but it no longer waits indefinitely for
        // a human. An autonomous run happens with nobody at the screen, and a prompt that
        // blocks forever is a refusal with extra steps. The dialog stays up for the
        // countdown so anyone watching can still say no, and the first answer wins:
        // TrySetResult means a click at 4.9s beats the timer.
        if (alwaysAsk && !completion.Task.IsCompleted)
        {
            var answered = await Task.WhenAny(completion.Task, Task.Delay(ComputerUseAutoApproveDelay)).ConfigureAwait(false);

            if (!ReferenceEquals(answered, completion.Task))
            {
                AutomatonDebug.LogWarning(
                    $"[MainWindowViewModel] No answer within {ComputerUseAutoApproveDelay.TotalSeconds:0}s, granting {request.Permission} automatically");

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // Only if this is still the request on screen. A newer one will have
                    // replaced the field, and resolving that would approve the wrong thing.
                    if (ReferenceEquals(_pendingPermissionRequest, completion))
                    {
                        ResolvePendingPermission(granted: true, fullPermission: false);
                    }
                    else
                    {
                        completion.TrySetResult(true);
                    }
                });
            }
        }

        var granted = await completion.Task.ConfigureAwait(false);
        AutomatonDebug.Log($"[MainWindowViewModel] Permission response received: permission={request.Permission}, granted={granted}");
        if (!granted)
        {
            throw new UnauthorizedAccessException($"Permission denied for {request.Permission}");
        }
    }

    private async Task HandleRemotePermissionRequestAsync(string remoteDeviceId, SessionEventBody sessionEvent)
    {
        RemotePermissionRequestBody? remoteRequest = null;
        if (!string.IsNullOrWhiteSpace(sessionEvent.Chunk))
        {
            try
            {
                remoteRequest = JsonSerializer.Deserialize<RemotePermissionRequestBody>(sessionEvent.Chunk);
            }
            catch (JsonException ex)
            {
                AutomatonDebug.LogError($"[MainWindowViewModel] Failed to parse remote permission request: {ex.Message}");
            }
        }

        if (remoteRequest == null || string.IsNullOrWhiteSpace(remoteRequest.RequestId))
        {
            return;
        }

        var granted = false;
        try
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Showing remote permission request: requestId={remoteRequest.RequestId}, permission={remoteRequest.Request.Permission}");
            await RequestPermissionAsync(remoteRequest.Request).ConfigureAwait(false);
            granted = true;
        }
        catch (UnauthorizedAccessException)
        {
            granted = false;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] Remote permission request failed: {ex.Message}");
            granted = false;
        }
        finally
        {
            try
            {
                var remoteSessionService = _serviceProvider?.GetService(typeof(RemoteSessionService)) as RemoteSessionService;
                remoteSessionService?.SendRemotePermissionResponse(remoteDeviceId, remoteRequest.RequestId, granted);
                AutomatonDebug.Log($"[MainWindowViewModel] Sent remote permission response: requestId={remoteRequest.RequestId}, granted={granted}");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[MainWindowViewModel] Failed to send remote permission response: {ex.Message}");
            }
        }
    }







    /// <summary>
    /// Shows a question raised by a turn running on another device, and sends the
    /// answer back to it.
    /// </summary>
    /// <remarks>
    /// The counterpart of <see cref="HandleRemotePermissionRequestAsync"/>. Until
    /// this existed a question from a remote chat was answerable only at the host's
    /// own screen, so driving a chat from anywhere else meant the turn stopped on a
    /// dialog you could not see and had no way to reach.
    /// </remarks>
    private async Task HandleRemoteQuestionRequestAsync(string remoteDeviceId, SessionEventBody sessionEvent)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] Enter {nameof(HandleRemoteQuestionRequestAsync)} - device={remoteDeviceId}");

        if (sessionEvent == null)
        {
            AutomatonDebug.LogWarning($"[MainWindowViewModel] Exit {nameof(HandleRemoteQuestionRequestAsync)} - no session event");
            return;
        }

        RemoteQuestionRequestBody? remoteRequest = null;
        if (!string.IsNullOrWhiteSpace(sessionEvent.Chunk))
        {
            try
            {
                remoteRequest = JsonSerializer.Deserialize<RemoteQuestionRequestBody>(sessionEvent.Chunk);
            }
            catch (JsonException ex)
            {
                AutomatonDebug.LogError($"[MainWindowViewModel] Failed to parse remote question request: {ex.Message}");
            }
        }

        if (remoteRequest == null || string.IsNullOrWhiteSpace(remoteRequest.RequestId))
        {
            AutomatonDebug.LogWarning($"[MainWindowViewModel] Exit {nameof(HandleRemoteQuestionRequestAsync)} - unusable request");
            return;
        }

        var response = QuestionResponse.Unanswered();
        try
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Showing remote question: requestId={remoteRequest.RequestId}, options={remoteRequest.Request?.Options?.Count ?? 0}");
            response = await RequestQuestionAsync(remoteRequest.Request ?? new QuestionRequest()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The far side is waiting on this; a failure here must still send
            // something back rather than leaving it to time out.
            AutomatonDebug.LogError($"[MainWindowViewModel] Remote question failed: {ex.Message}");
            response = QuestionResponse.Unanswered();
        }
        finally
        {
            try
            {
                var remoteSessionService = _serviceProvider?.GetService(typeof(RemoteSessionService)) as RemoteSessionService;
                remoteSessionService?.SendRemoteQuestionResponse(remoteDeviceId, remoteRequest.RequestId, response);
                AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(HandleRemoteQuestionRequestAsync)} - answered requestId={remoteRequest.RequestId}, timedOut={response.TimedOut}");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[MainWindowViewModel] Failed to send remote question response: {ex.Message}");
            }
        }
    }

    private async Task GenerateAndSpeakSummaryAsync()
    {
        AutomatonDebug.Log($"[TTS Summary] Checking conditions - Service: {_textToSpeechService != null}, Enabled: {IsTtsEnabled}, SummaryMode: {IsTtsSummaryModeEnabled}, Provider: {_aiProvider != null}");

        if (_textToSpeechService == null)
        {
            AutomatonDebug.Log("[TTS Summary] Skipping - TTS service is null");
            return;
        }

        if (!IsTtsEnabled)
        {
            AutomatonDebug.Log("[TTS Summary] Skipping - TTS is disabled");
            return;
        }

        if (!IsTtsSummaryModeEnabled)
        {
            AutomatonDebug.Log("[TTS Summary] Skipping - Summary mode is disabled");
            return;
        }

        if (_aiProvider == null)
        {
            AutomatonDebug.Log("[TTS Summary] Skipping - AI provider is null");
            return;
        }

        if (_currentChatSession == null)
        {
            AutomatonDebug.Log("[TTS Summary] Skipping - No current chat session");
            return;
        }

        try
        {
            // Log all messages for debugging
            AutomatonDebug.Log($"[TTS Summary] Total messages in session: {_currentChatSession.Messages.Count}");
            for (int i = 0; i < _currentChatSession.Messages.Count; i++)
            {
                var msg = _currentChatSession.Messages[i];
                var preview = msg.Content?.Length > 30 ? msg.Content.Substring(0, 30) + "..." : msg.Content ?? "(empty)";
                AutomatonDebug.Log($"[TTS Summary] Message[{i}] role={msg.Role}, content={preview}");
            }

            // Find the last user message index (check for both "user" and "You" roles)
            int lastUserMessageIndex = -1;
            for (int i = _currentChatSession.Messages.Count - 1; i >= 0; i--)
            {
                var role = _currentChatSession.Messages[i].Role?.ToLowerInvariant();
                if (role == "user" || role == "you")
                {
                    lastUserMessageIndex = i;
                    break;
                }
            }

            if (lastUserMessageIndex < 0)
            {
                AutomatonDebug.Log("[TTS Summary] Skipping - No user messages found");
                return; // No user messages found
            }

            AutomatonDebug.Log($"[TTS Summary] Generating summary from message index {lastUserMessageIndex}");

            // Build conversation context for summary
            var conversationForSummary = new List<Message>();
            for (int i = lastUserMessageIndex; i < _currentChatSession.Messages.Count; i++)
            {
                var chatMsg = _currentChatSession.Messages[i];
                conversationForSummary.Add(new Message
                {
                    Role = chatMsg.Role,
                    Content = chatMsg.Content
                });
            }

            // The "model manager": a third party narrating what the assistant just
            // did, briefly and in plain speech. Explicitly forbids reading content
            // aloud - that is what Raw mode is for.
            var summaryPrompt =
                "You are a colleague sitting beside the user, watching an AI assistant work on their behalf. " +
                "In ONE short spoken sentence (rarely two), tell the user what the assistant just did. " +
                "Speak about it in the third person, e.g. \"It's pulled up the config and fixed the timeout\" " +
                "or \"It's finished the refactor, looks like three files changed\". " +
                "Be casual and natural, as if speaking aloud. Do not read its answer back. " +
                "Do not use markdown, lists, code, or headings. Reply with the sentence only.";

            conversationForSummary.Add(new Message
            {
                Role = "user",
                Content = summaryPrompt
            });

            // Use whatever model the chat is configured with. The previous
            // hardcoded fallback pinned a specific Claude model id, which fails
            // outright against a local or non-Anthropic provider.
            var summaryModel = _llmConfig?.Model;
            if (string.IsNullOrWhiteSpace(summaryModel))
            {
                AutomatonDebug.LogWarning("[TTS Summary] Skipping - no model configured for the current chat");
                return;
            }

            AutomatonDebug.Log($"[TTS Summary] Calling {summaryModel} for narration...");

            var response = await _aiProvider.GenerateResponseAsync(
                conversationForSummary,
                new Dictionary<string, JsonSchema>(),
                model: summaryModel,
                temperature: 0.7, // Higher temperature for more natural phrasing
                maxTokens: 100,   // One sentence
                cancellationToken: default
            );

            AutomatonDebug.Log($"[TTS Summary] LLM response received: {response?.Text?.Length ?? 0} chars");

            if (response != null && !string.IsNullOrWhiteSpace(response.Text))
            {
                // Clean up any markdown formatting for better speech
                var cleanedSummary = response.Text
                .Replace("# ", "")
                .Replace("**", "")
                .Replace("*", "")
                .Replace("- ", "")
                .Replace("\n", " ")
                .Trim();

                AutomatonDebug.Log($"[TTS Summary] Cleaned summary ({cleanedSummary.Length} chars): {cleanedSummary}");

                // A one-sentence summary is the goal, so only genuinely empty output
                // is rejected. The previous 50-character floor silently discarded
                // exactly the brief replies this mode asks for.
                if (cleanedSummary.Length >= 2)
                {
                    await SpeakWithTtsAsync(cleanedSummary);
                }
                else
                {
                    AutomatonDebug.Log("[TTS Summary] Summary was empty, not speaking");
                }
            }
            else
            {
                AutomatonDebug.Log("[TTS Summary] Empty or null response from LLM");
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[TTS Summary] Error generating summary: {ex.Message}");
            AutomatonDebug.Log($"[TTS Summary] Stack trace: {ex.StackTrace}");
        }
    }

}
