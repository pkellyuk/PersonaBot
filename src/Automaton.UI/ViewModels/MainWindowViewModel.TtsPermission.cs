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



    private async Task RequestPermissionAsync(PermissionRequest request)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] RequestPermissionAsync entered: permission={request.Permission}, fullMode={_fullPermissionMode}");
        if (_fullPermissionMode)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Auto-allowing permission due to FULL mode: {request.Permission}");
            return;
        }

        var title = $"Permission Request: {request.Permission}";
        var message = BuildPermissionMessage(request);
        var details = BuildPermissionDetails(request);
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

            // Create a summary prompt - conversational and very brief, like telling a friend
            var summaryPrompt = $"In one or two short sentences, as if casually telling a friend what happened in this conversation, what did we accomplish or what was discussed? Be natural and conversational.";

            conversationForSummary.Add(new Message
            {
                Role = "user",
                Content = summaryPrompt
            });

            AutomatonDebug.Log($"[TTS Summary] Calling LLM for conversational summary...");

            // Get summary from LLM
            var response = await _aiProvider.GenerateResponseAsync(
            conversationForSummary,
            new Dictionary<string, JsonSchema>(),
            model: _llmConfig?.Model ?? "claude-sonnet-4-20250514",
            temperature: 0.7, // Higher temperature for more natural summaries
            maxTokens: 100, // Keep it very short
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

                AutomatonDebug.Log($"[TTS Summary] Cleaned summary ({cleanedSummary.Length} chars): {cleanedSummary.Substring(0, Math.Min(100, cleanedSummary.Length))}...");

                if (cleanedSummary.Length > 50) // Only speak if summary is meaningful
                {
                    await SpeakWithTtsAsync(cleanedSummary);
                }
                else
                {
                    AutomatonDebug.Log("[TTS Summary] Summary too short, not speaking");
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
