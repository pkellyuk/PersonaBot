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

            const int maxToolRoundTrips = 800;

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

                // This legacy loop does not go through ConversationTurnProcessor, so it attaches
                // the per-request context (the goal digest) itself. On a copy: what is saved is
                // session.Context.Messages, which never carries it.
                session.Context.AvailableToolIds = toolSchemas.Keys.ToList();
                var requestMessages = Automaton.Core.Services.RequestContext.RequestContextProviders.Apply(session.Context, toolSchemas.Keys);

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
                        requestMessages,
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

            // Complete the automaton iteration, for this chat's loop and no other.
            _automatonControlService?.CompleteIteration(session.Context, DateTimeOffset.UtcNow, turnCompletedSuccessfully ? null : "the automated turn did not complete");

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
        var injectedTurn = _automatonControlService.TryBeginIteration(session.Context, now);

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

        // Normal chats are sent through the protocol path (SendProtocolConversationMessageAsync),
        // which runs the turn in ConversationTurnProcessor wherever the chat lives - this
        // process or a headless host. The injected prompt takes the same road, so an automated
        // turn gets the goal digest, the loop guards, compaction and host routing exactly as a
        // typed one does. The private loop below is only for hosts without that path.
        if (_serviceProvider != null)
        {
            await SendAutomatonPromptViaProtocolAsync(session, injectedTurn.Prompt);
            return;
        }

        await ProcessAutomatonPromptAsync(session, injectedTurn.Prompt);
    }

    private async Task SendAutomatonPromptViaProtocolAsync(ChatSessionState session, string prompt)
    {
        AutomatonDebug.Log($"[AUTOMATON] SendAutomatonPromptViaProtocolAsync: Entry - session={session?.Key ?? "<null>"}");
        if (session == null || string.IsNullOrWhiteSpace(prompt))
        {
            AutomatonDebug.LogWarning("[AUTOMATON] SendAutomatonPromptViaProtocolAsync: Exit - no session or prompt");
            return;
        }

        string? error = null;
        try
        {
            await SendProtocolConversationMessageAsync(session, prompt);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            AutomatonDebug.LogError($"[AUTOMATON] SendAutomatonPromptViaProtocolAsync: the automated turn failed - {ex.Message}");
        }
        finally
        {
            _automatonControlService?.CompleteIteration(session.Context, DateTimeOffset.UtcNow, error);
            if (_automatonControlService?.IsRunningFor(session.Context) == true)
            {
                UpdateSessionStatus(session, "Auto mode ON", false);
            }

            UpdateAutomationLoopTimerState();
            AutomatonDebug.Log($"[AUTOMATON] SendAutomatonPromptViaProtocolAsync: Exit - session={session.Key}, error={error ?? "none"}");
        }
    }

    /// <summary>
    /// "Work on this goal" on the Goals board: binds the current chat to the goal, so its status
    /// goes to the model with every message, and leaves a starter line in the composer for the
    /// human to send or change. Nothing is sent on their behalf.
    /// </summary>
    private void OnWorkOnGoalRequested(string goalId, string goalTitle, string starter)
    {
        var session = _currentChatSession;
        var sessionId = session?.Context?.SessionId;
        var projectId = session?.Context?.ProjectId;
        AutomatonDebug.Log($"[GOALS] OnWorkOnGoalRequested: goal={goalId}, session={sessionId ?? "<none>"}, project={projectId ?? "<none>"}");

        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(projectId))
        {
            AddErrorMessage("Open a chat in this project first, then choose the goal for it to work on.");
            return;
        }

        Task.Run(() =>
        {
            try
            {
                new Automaton.Core.Services.Goals.GoalTrackingService().Bind(
                    Automaton.Core.Services.Goals.GoalCaller.ForHuman(projectId!), sessionId!, goalId);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[GOALS] OnWorkOnGoalRequested: could not bind {sessionId} to {goalId} - {ex.Message}");
                Avalonia.Threading.Dispatcher.UIThread.Post(() => AddErrorMessage($"Could not set this chat to work on the goal: {ex.Message}"));
            }
        }).FireAndForget();

        InputText = string.IsNullOrWhiteSpace(InputText) ? starter : InputText.TrimEnd() + "\n\n" + starter;
        StatusText = $"This chat is working on: {goalTitle}";
    }

    /// <summary>
    /// The loop stopped itself: the goal is finished or handed over, it ran out of budget, or
    /// turns went by without recorded progress. Says why, once, and turns the switch off.
    /// </summary>
    private void OnAutomatonLoopStopped(string sessionId, string reason)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var session = _currentChatSession;
            AutomatonDebug.Log($"[AUTOMATON] OnAutomatonLoopStopped: session={sessionId}, current={session?.Context?.SessionId ?? "<none>"} - {reason}");

            if (session?.Context == null || !string.Equals(session.Context.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }

            AddSystemMessage(reason);
            SetActiveThreadAutomationToggle(false);
            if (_activeChatThread != null)
            {
                _activeChatThread.IsAutomationEnabled = false;
            }

            UpdateSessionStatus(session, "Auto mode OFF", false);
            UpdateAutomationLoopTimerState();
        });
    }

}
