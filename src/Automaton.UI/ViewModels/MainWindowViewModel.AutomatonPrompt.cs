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
    // AUTOMATON PROMPT INJECTION
    // ============================================================================


    private async Task ProcessAutomatonPromptAsync(ChatSessionState session, string prompt)
    {
        if (_toolRegistry == null)
        {
            return;
        }

        if (!await EnsureChatModelAppliedAsync(session))
        {
            return;
        }

        RefreshSystemPromptIfSafe(session);

        using var generationCts = new CancellationTokenSource();
        session.GenerationCancellation = generationCts;
        if (ReferenceEquals(session, _currentChatSession))
        {
            _generationCancellation = generationCts;
        }

        session.Context.CancellationToken = generationCts.Token;
        UpdateSessionStatus(session, "Automaton processing", true);
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(IsInputEnabled));
        OnPropertyChanged(nameof(CanStopGeneration));
        _sendMessageCommand?.NotifyCanExecuteChanged();
        _stopGenerationCommand?.NotifyCanExecuteChanged();

        var turnCompletedSuccessfully = false;
        try
        {
            // Add the automaton prompt to context messages
            session.Context.Messages.Add(new Message
            {
                Id = Guid.NewGuid().ToString(),
                Role = "user",
                Content = prompt
            });

            const int maxToolRoundTrips = 8000;

            for (var roundTrip = 0; roundTrip < maxToolRoundTrips; roundTrip++)
            {
                var shouldCompact = ShouldRunCompaction(session.Context);
                if (shouldCompact && ReferenceEquals(session, _currentChatSession))
                {
                    BeginCompactionNotificationDialog();
                }

                var compaction = await CompactContextToFitIfNeededAsync(session.Context);
                if (compaction.Applied)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        UpdateSessionContextUsage(session);
                        if (ReferenceEquals(session, _currentChatSession))
                        {
                            ShowCompactionNotificationDialog(compaction.StartingTokens, compaction.FinalTokens, compaction.TriggerTokens, compaction.LimitTokens);
                        }
                        if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                        {
                            OnRequestScrollToBottom();
                        }
                    });
                }
                else if (shouldCompact && ReferenceEquals(session, _currentChatSession))
                {
                    CloseCompactionNotification();
                }

                var toolSchemas = await GetToolSchemasAsync(_toolRegistry);

                // Show a live assistant message while tokens stream in.
                var bufferedAssistantText = new StringBuilder();
                ChatMessage? streamingMessage = null;
                var streamingMessageId = Guid.NewGuid().ToString();
                var acceptStreamingDeltas = true;

                Action<string> textDeltaCallback = CreateStreamingDeltaHandler(bufferedAssistantText, delta =>
                {
                    var assistantMessage = GetOrCreateStreamingAssistantUiMessage(session, ref streamingMessage);
                    assistantMessage.AppendStreamingContent(delta);
                    UpdateStreamingContextUsage(session);

                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                    {
                        OnRequestScrollToBottom();
                    }
                }, () => acceptStreamingDeltas);

                // Call with auto-retry for connection errors
                AIResponse? response = null;
                var retryCount = 0;
                const int maxRetries = 20;
                const int baseDelayMs = 2000;

                while (retryCount < maxRetries && !generationCts.Token.IsCancellationRequested)
                {
                    try
                    {
                        response = await _aiProvider.GenerateResponseAsync(
                        session.Context.Messages!,
                        toolSchemas,
                        model: _llmConfig?.Model ?? "claude-sonnet-4-20250514",
                        temperature: _llmConfig?.Temperature ?? 0.7,
                        maxTokens: _llmConfig?.MaxTokens ?? 4096,
                        cancellationToken: generationCts.Token,
                        textDeltaCallback: textDeltaCallback);
                        break; // Success, exit retry loop
                    }
                    catch (HttpRequestException ex) when (ex.Message.Contains("server error") || ex.Message.Contains("Connection lost") || ex.Message.Contains("invalid response"))
                    {
                        retryCount++;
                        var delayMs = baseDelayMs * retryCount; // Exponential backoff
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            var retryMsg = $"Llama.cpp server connection failed (attempt {retryCount}/{maxRetries}). Retrying in {delayMs / 1000}s...";
                            AutomatonDebug.Log($"[UIUPDATE] Appending retry message: {retryMsg}");
                            session.Messages.Add(ChatMessage.SystemMessage(retryMsg));
                            if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                            {
                                OnRequestScrollToBottom();
                            }
                        });
                        await Task.Delay(delayMs, generationCts.Token);
                    }
                }

                if (response == null)
                {
                    break;
                }

                session.Context.Messages.Add(CreateAssistantMessage(streamingMessageId, response));

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    acceptStreamingDeltas = false;
                    FinalizeStreamingAssistantUiMessage(session, response, bufferedAssistantText, ref streamingMessage);
                });

                if (response.ToolCalls.Count == 0)
                {
                    break;
                }

                await ProcessToolCallsAsync(response.ToolCalls, session);

                if (roundTrip == maxToolRoundTrips - 1)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        AutomatonDebug.Log($"[UIUPDATE] Appending max round trips message");
                        session.Messages.Add(ChatMessage.SystemMessage("Stopped after reaching the tool round-trip limit."));
                        if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                        {
                            OnRequestScrollToBottom();
                        }
                    });
                }
            }

            turnCompletedSuccessfully = true;
        }
        catch (OperationCanceledException) when (generationCts.IsCancellationRequested)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                AutomatonDebug.Log($"[UIUPDATE] Appending cancelled message");
                session.Messages.Add(ChatMessage.SystemMessage("Automaton generation cancelled."));
                if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                {
                    OnRequestScrollToBottom();
                }
            });
        }
        catch (Exception ex)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                AutomatonDebug.Log($"[UIUPDATE] Appending automaton error: {ex.Message}");
                session.Messages.Add(ChatMessage.ErrorMessage($"Automaton error: {ex.Message}"));
            });
        }
        finally
        {
            session.Context.CancellationToken = CancellationToken.None;

            UpdateSessionContextUsage(session);
            await SaveStateAfterMessageAsync(session);

            session.GenerationCancellation = null;
            if (ReferenceEquals(session, _currentChatSession))
            {
                _generationCancellation = null;
            }

            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(IsInputEnabled));
            OnPropertyChanged(nameof(CanStopGeneration));
            _sendMessageCommand?.NotifyCanExecuteChanged();
            _stopGenerationCommand?.NotifyCanExecuteChanged();

            var roleContinuationTriggered = false;
            if (turnCompletedSuccessfully)
            {
                UpdateSessionStatus(session, "Roles running", true);
                var roleResponseCount = await RunConfiguredRolesAsync(session, prompt, isAutomationTurn: true);
                UpdateSessionContextUsage(session);
                await SaveStateAfterMessageAsync(session);
                if (roleResponseCount > 0)
                {
                    roleContinuationTriggered = true;
                    await ContinueFromRoleFeedbackAsync(session);
                }
            }

            if (!roleContinuationTriggered)
            {
                UpdateSessionStatus(session, "Auto mode ON", false);
                OnPropertyChanged(nameof(CanSend));
                OnPropertyChanged(nameof(IsInputEnabled));
                OnPropertyChanged(nameof(CanStopGeneration));
                _sendMessageCommand?.NotifyCanExecuteChanged();
                _stopGenerationCommand?.NotifyCanExecuteChanged();
            }

            // Complete the automaton iteration
            _automatonControlService?.CompleteIteration(DateTimeOffset.UtcNow);

            // Notify that processing is complete (for focus restoration)
            if (!roleContinuationTriggered && ReferenceEquals(session, _currentChatSession))
            {
                ProcessingCompleted?.Invoke(this, EventArgs.Empty);
            }

            // Check for next automaton prompt
            if (!roleContinuationTriggered && ReferenceEquals(session, _currentChatSession))
            {
                await TryInjectAutomatonPromptAsync();
            }
        }
    }


    private async Task TryInjectAutomatonPromptAsync()
    {
        // DISABLE AUTO INJECTION HERE IF NEEDED
        //return;
        var session = _currentChatSession;
        if (session == null || _automatonControlService == null || _toolRegistry == null)
        {
            return;
        }

        if (!IsProjectThreadActive || !ActiveThreadAutomationEnabled || _activeChatThread == null)
        {
            return;
        }

        if (IsProcessing || session.GenerationCancellation != null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var injectedTurn = _automatonControlService.TryBeginIteration(session.Context.Directory, now);

        if (injectedTurn == null)
        {
            return;
        }

        // Display system message about the injection
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            AutomatonDebug.Log($"[UIUPDATE] Appending automaton injection message: {injectedTurn.SystemMessage}");
            Messages.Add(ChatMessage.SystemMessage(injectedTurn.SystemMessage));
            if (IsAtBottom)
            {
                OnRequestScrollToBottom();
            }
        });

        // Small delay to allow UI to update
        await Task.Delay(500);

        // Automatically send the automaton prompt
        await ProcessAutomatonPromptAsync(session, injectedTurn.Prompt);
    }

}
