using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    // ============================================================================
    // QUEUE SYSTEM METHODS
    // ============================================================================

        /// <summary>
        /// Adds a user message to the queue when LLM is busy
        /// </summary>
        private void QueueUserInput(ChatSessionState session, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            int queuedCount;
            lock (_queueLock)
            {
                session.QueuedInputs.Add(new QueuedInputItem(Guid.NewGuid().ToString(), text, DateTimeOffset.Now));
                queuedCount = session.QueuedInputs.Count;
            }

            UpdateQueueUiIfCurrent(session);

            // Show a message that the input was queued
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                session.Messages.Add(ChatMessage.SystemMessage($"Message queued ({queuedCount} in queue). You can continue typing."));
                if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                {
                    OnRequestScrollToBottom();
                }
            });
        }

        /// <summary>
        /// Attempts to dequeue the next message from the queue
        /// </summary>
        private bool TryDequeueQueuedInput(ChatSessionState session, out string? text)
        {
            text = null;

            lock (_queueLock)
            {
                if (session.QueuedInputs.Count == 0)
                {
                    return false;
                }

                text = session.QueuedInputs[0].Text;
                session.QueuedInputs.RemoveAt(0);
            }

            UpdateQueueUiIfCurrent(session);
            return true;
        }

        /// <summary>
        /// Cancels and removes a queued message by its ID
        /// </summary>
        public void CancelQueuedInput(string? id)
        {
            var session = _currentChatSession;
            if (session == null)
            {
                return;
            }

            lock (_queueLock)
            {
                session.QueuedInputs.RemoveAll(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            }

            UpdateQueueUi();
        }

        /// <summary>
        /// Makes a queued message immediate (moves to front of queue and optionally cancels current response)
        /// </summary>
        public void MakeQueuedInputImmediate(string? id)
        {
            var session = _currentChatSession;
            if (session == null)
            {
                return;
            }

            bool shouldCancelCurrentResponse;

            lock (_queueLock)
            {
                var index = session.QueuedInputs.FindIndex(item => string.Equals(item.Id, id, StringComparison.Ordinal));
                if (index < 0)
                {
                    return;
                }

                var item = session.QueuedInputs[index];
                session.QueuedInputs.RemoveAt(index);
                session.QueuedInputs.Insert(0, item);

                shouldCancelCurrentResponse = session.IsProcessing;
            }

            if (shouldCancelCurrentResponse)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    session.Messages.Add(ChatMessage.SystemMessage("Queued message moved to front. Stopping current LLM response."));
                });

                // Go through StopGeneration rather than cancelling the CTS directly.
                // A bare Cancel() with UserCancellationRequested still false is what
                // the send loop treats as a timeout/disconnect, so it retried the very
                // message we were trying to interrupt and the queue never drained; on
                // a remote conversation it also has to send conversation_stop, or the
                // host device just keeps generating.
                Avalonia.Threading.Dispatcher.UIThread.Post(StopGeneration);
            }

            UpdateQueueUi();
        }

        /// <summary>
        /// Updates the queue UI properties and collection
        /// </summary>
        private void UpdateQueueUi()
        {
            var session = _currentChatSession;
            List<QueuedInputItem> currentQueue;
            lock (_queueLock)
            {
                currentQueue = session?.QueuedInputs.ToList() ?? [];
            }

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(session, _currentChatSession))
                {
                    return;
                }

                _queuedMessages.Clear();
                int index = 0;
                foreach (var item in currentQueue)
                {
                    _queuedMessages.Add(new QueuedInputItemViewModel(item, index + 1));
                    index++;
                }

                QueueCount = currentQueue.Count;
                HasQueuedItems = currentQueue.Count > 0;
                QueueStatusText = currentQueue.Count == 0 ? string.Empty : $"Queue ({currentQueue.Count})";

                OnPropertyChanged(nameof(QueuedMessages));
            });

            QueueChanged?.Invoke(this, EventArgs.Empty);
        }

        private void UpdateQueueUiIfCurrent(ChatSessionState session)
        {
            if (ReferenceEquals(session, _currentChatSession))
            {
                UpdateQueueUi();
            }
            else
            {
                QueueChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private void ClearQueuedInputs(ChatSessionState session)
        {
            lock (_queueLock)
            {
                session.QueuedInputs.Clear();
            }

            UpdateQueueUiIfCurrent(session);
        }

        /// <summary>
        /// Processes queued messages after the current message completes
        /// </summary>
        private async Task ProcessQueueAfterCompletionAsync(ChatSessionState session)
        {
            // Small delay to allow UI to update
            await Task.Delay(100);

            if (!TryDequeueQueuedInput(session, out var queuedText) || string.IsNullOrEmpty(queuedText))
            {
                return;
            }

            // Show system message
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                session.Messages.Add(ChatMessage.SystemMessage($"Processing queued message..."));
                if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                {
                    OnRequestScrollToBottom();
                }
            });

            // Process the queued message through the same route as the owning chat.
            if (_serviceProvider != null)
            {
                await SendProtocolConversationMessageAsync(session, queuedText);
            }
            else
            {
                await ProcessQueuedMessageAsync(session, queuedText);
            }
        }

        /// <summary>
        /// Processes a single queued message
        /// </summary>
        private async Task ProcessQueuedMessageAsync(
            ChatSessionState session,
            string userMessage,
            bool showUserMessage = true,
            bool runConfiguredRolesAfterCompletion = true)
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

            // Add user message to the conversation
            if (showUserMessage)
            {
                session.Messages.Add(ChatMessage.UserMessage(userMessage));
                if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                {
                    OnRequestScrollToBottom();
                }
            }
            session.Context.Messages.Add(new Message
            {
                Id = Guid.NewGuid().ToString(),
                Role = "user",
                Content = userMessage
            });

            using var generationCts = new CancellationTokenSource();
            session.GenerationCancellation = generationCts;
            if (ReferenceEquals(session, _currentChatSession))
            {
                _generationCancellation = generationCts;
            }
            session.Context.CancellationToken = generationCts.Token;

            UpdateSessionStatus(session, "LLM busy", true);
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(IsInputEnabled));
            OnPropertyChanged(nameof(CanStopGeneration));
            _sendMessageCommand?.NotifyCanExecuteChanged();
            _stopGenerationCommand?.NotifyCanExecuteChanged();

            var turnCompletedSuccessfully = false;
            try
            {
                const int maxToolRoundTripsPerUserMessage = 8000;

                for (var roundTrip = 0; roundTrip < maxToolRoundTripsPerUserMessage; roundTrip++)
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
                            ShowCompactionNotificationDialog(compaction.StartingTokens, compaction.FinalTokens, compaction.TriggerTokens, compaction.LimitTokens);
                            UpdateSessionContextUsage(session);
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
                                session.Messages.Add(ChatMessage.SystemMessage($"Llama.cpp server connection failed (attempt {retryCount}/{maxRetries}). Retrying in {delayMs/1000}s..."));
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

                    if (roundTrip == maxToolRoundTripsPerUserMessage - 1)
                    {
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            session.Messages.Add(ChatMessage.SystemMessage("Stopped after reaching the tool round-trip limit."));
                        });
                    }
                }

                turnCompletedSuccessfully = true;
            }
            catch (OperationCanceledException) when (generationCts.IsCancellationRequested)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    session.Messages.Add(ChatMessage.SystemMessage("LLM generation cancelled."));
                });
            }
            catch (Exception ex)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    session.Messages.Add(ChatMessage.ErrorMessage($"Error: {ex.Message}"));
                });
            }
            finally
            {
                session.Context.CancellationToken = CancellationToken.None;

                // Update token count display after message processing
                UpdateSessionContextUsage(session);

                // Save conversation state after each message is processed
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
                if (turnCompletedSuccessfully && runConfiguredRolesAfterCompletion)
                {
                    UpdateSessionStatus(session, "Roles running", true);
                    var roleResponseCount = await RunConfiguredRolesAsync(session, userMessage, isAutomationTurn: false);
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
                    UpdateSessionStatus(session, "Ready", false);
                    OnPropertyChanged(nameof(CanSend));
                    OnPropertyChanged(nameof(IsInputEnabled));
                    OnPropertyChanged(nameof(CanStopGeneration));
                    _sendMessageCommand?.NotifyCanExecuteChanged();
                    _stopGenerationCommand?.NotifyCanExecuteChanged();
                }

                // Notify that processing is complete
                if (!roleContinuationTriggered && ReferenceEquals(session, _currentChatSession))
                {
                    ProcessingCompleted?.Invoke(this, EventArgs.Empty);
                }

                // Process next queued message if any
                if (!roleContinuationTriggered)
                {
                    await ProcessQueueAfterCompletionAsync(session);
                }
            }
        }

}
