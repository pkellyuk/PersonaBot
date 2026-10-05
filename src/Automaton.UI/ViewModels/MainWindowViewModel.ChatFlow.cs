using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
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
using Automaton.Tools.Tools;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    private static Action<string> CreateStreamingDeltaHandler(
        StringBuilder bufferedAssistantText,
        Action<string> applyDeltaBatchOnUi,
        Func<bool>? shouldAcceptDelta = null)
    {
        var gate = new object();
        var pendingUiDelta = new StringBuilder();
        var drainScheduled = 0;

        void ScheduleDrain()
        {
            if (Interlocked.Exchange(ref drainScheduled, 1) != 0)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                string deltaBatch;
                lock (gate)
                {
                    deltaBatch = pendingUiDelta.ToString();
                    pendingUiDelta.Clear();
                }

                Interlocked.Exchange(ref drainScheduled, 0);

                if (!string.IsNullOrEmpty(deltaBatch) && (shouldAcceptDelta?.Invoke() ?? true))
                    applyDeltaBatchOnUi(deltaBatch);

                lock (gate)
                {
                    if (pendingUiDelta.Length > 0)
                        ScheduleDrain();
                }
            });
        }

        return delta =>
        {
            if (string.IsNullOrEmpty(delta))
                return;

            if (!(shouldAcceptDelta?.Invoke() ?? true))
                return;

            lock (bufferedAssistantText)
                bufferedAssistantText.Append(delta);

            lock (gate)
                pendingUiDelta.Append(delta);

            ScheduleDrain();
        };
    }

    // ══════════════════════════════════════════════
    // SendMessageAsync — orchestration (decomposed)
    // ══════════════════════════════════════════════
    private async Task SendMessageAsync()
    {
        AutomatonDebug.Log($"[ChatFlow] Enter {nameof(SendMessageAsync)}");
        AutomatonDebug.Log("[TTS] SendMessageAsync called!");
        var session = _currentChatSession;
        // An attachment with no typed text is a real turn - "look at this" with a pasted
        // screenshot - so empty input only blocks the send when nothing is staged either.
        if ((string.IsNullOrWhiteSpace(InputText) && !HasPendingAttachments) || session == null || session.IsReadOnly)
        {
            AutomatonDebug.Log("[TTS] SendMessageAsync early return due to empty input, missing session, or read-only session");
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(SendMessageAsync)} (empty input / no session / read-only)");
            return;
        }

        // The Send button is off while this chat compacts; Enter and a spoken turn come
        // straight here. What was typed stays in the box for when it has finished.
        if (session.IsCompacting)
        {
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(SendMessageAsync)} (chat {session.Key} is compacting; input held)");
            StatusText = "Compacting context - send again when it has finished";
            return;
        }

        // Director mode is an explicit alternate destination for the shared composer.
        // It exits before slash commands, protocol dispatch, context insertion, or the
        // normal chat provider can observe the text.
        if (IsChatDirectorComposerMode)
        {
            await SendChatDirectorTypedMessageAsync(session);
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(SendMessageAsync)} (chat Director)");
            return;
        }

        if (!await HandleSlashCommandPreFlightAsync())
        {
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(SendMessageAsync)} (slash command handled)");
            return;
        }

        if (TrySendViaProtocolService(session))
        {
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(SendMessageAsync)} (protocol service)");
            return;
        }

        // LEGACY FALLBACK: normal chats, including chats for the local machine, use
        // SendProtocolConversationMessageAsync above. This branch is retained only
        // for old/non-DI hosts and should not be treated as the active chat path.
        if (_aiProvider == null || session.Context == null || _toolRegistry == null)
        {
            AutomatonDebug.Log("[TTS] SendMessageAsync early return due to null checks");
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(SendMessageAsync)} (null checks)");
            return;
        }

        var userMessage = PopPreparedUserMessage(session);
        if (userMessage == null)
        {
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(SendMessageAsync)} (queued / no user message)");
            return;
        }

        if (!await EnsureChatModelAppliedAsync(session))
        {
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(SendMessageAsync)} (chat model not applied)");
            return;
        }

        RefreshSystemPromptIfSafe(session);
        AddUserMessageToSession(session, userMessage);

        using var generationCts = BeginGeneration(session);

        var roleContinuationTriggered = await ExecuteConversationTurnAsync(session, userMessage, generationCts);
        await FinalizeTurnAsync(session, userMessage, roleContinuationTriggered);
        AutomatonDebug.Log($"[ChatFlow] Exit {nameof(SendMessageAsync)}");
    }

    // ══════════════════════════════════════════════
    // Pre-flight helpers
    // ══════════════════════════════════════════════

    /// <summary>Handles slash commands. Returns false if the caller should exit (command already handled).</summary>
    private async Task<bool> HandleSlashCommandPreFlightAsync()
    {
        AutomatonDebug.Log($"[ChatFlow] Enter {nameof(HandleSlashCommandPreFlightAsync)}");
        var result = await TryHandleSlashCommandAsync(InputText);
        if (result == SlashCommandResult.Exit)
        {
            CancelAllPendingOperations();
            System.Environment.Exit(0);
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(HandleSlashCommandPreFlightAsync)} (exit)");
            return false;
        }
        var handled = result != SlashCommandResult.Handled;
        AutomatonDebug.Log($"[ChatFlow] Exit {nameof(HandleSlashCommandPreFlightAsync)} -> {handled}");
        return handled;
    }

    /// <summary>
    /// Sends via the protocol conversation service. This is the normal route for
    /// both local-machine chats and remote-device chats; "local chat" no longer
    /// means the legacy in-process turn path below.
    /// </summary>
    private bool TrySendViaProtocolService(ChatSessionState session)
    {
        AutomatonDebug.Log($"[ChatFlow] Enter {nameof(TrySendViaProtocolService)}");
        if (_serviceProvider == null)
        {
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(TrySendViaProtocolService)} -> false (no service provider)");
            return false;
        }

        _ = SendProtocolConversationMessageAsync(session);
        AutomatonDebug.Log($"[ChatFlow] Exit {nameof(TrySendViaProtocolService)} -> true");
        return true;
    }

    /// <summary>Records, clears, and returns the user input. Handles queue-if-busy. Returns null if caller should abort.</summary>
    private string? PopPreparedUserMessage(ChatSessionState session)
    {
        AutomatonDebug.Log($"[ChatFlow] Enter {nameof(PopPreparedUserMessage)}");
        var userMessage = InputText.Trim();
        RecordInputHistory(session, userMessage);
        InputText = string.Empty;

        if (session.IsProcessing)
        {
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(PopPreparedUserMessage)} -> null (queued)");
            QueueUserInput(session, userMessage);
            return null;
        }

        AutomatonDebug.Log($"[ChatFlow] Exit {nameof(PopPreparedUserMessage)} -> user message ready");
        return userMessage;
    }

    /// <summary>Adds the user message to both the UI collection and the AI context.</summary>
    private void AddUserMessageToSession(ChatSessionState session, string userMessage)
    {
        AutomatonDebug.Log($"[ChatFlow] Enter {nameof(AddUserMessageToSession)}");
        AutomatonDebug.Log($"[UIUPDATE] Appending user message: {userMessage}");
        session.Messages.Add(ChatMessage.UserMessage(userMessage));
        if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
            OnRequestScrollToBottom();

        session.Context!.Messages.Add(new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "user",
            Content = userMessage
        });
        AutomatonDebug.Log($"[ChatFlow] Exit {nameof(AddUserMessageToSession)}");
    }

    /// <summary>Creates the CancellationTokenSource, wires it into the session, and updates UI state for "busy".</summary>
    private CancellationTokenSource BeginGeneration(ChatSessionState session)
    {
        AutomatonDebug.Log($"[ChatFlow] Enter {nameof(BeginGeneration)}");
        var cts = new CancellationTokenSource();
        session.GenerationCancellation = cts;
        _generationCancellation = cts;
        session.Context!.CancellationToken = cts.Token;

        UpdateSessionStatus(session, "LLM busy", true);
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanStopGeneration));
        _sendMessageCommand?.NotifyCanExecuteChanged();
        _stopGenerationCommand?.NotifyCanExecuteChanged();

        AutomatonDebug.Log($"[ChatFlow] Exit {nameof(BeginGeneration)}");
        return cts;
    }

    // ══════════════════════════════════════════════
    // Core turn execution
    // ══════════════════════════════════════════════

    /// <summary>
    /// Legacy in-process turn execution fallback. The shipping desktop app routes
    /// normal chat through SendProtocolConversationMessageAsync, even for the
    /// local machine. Keep changes here conservative unless reviving this path.
    ///
    /// Builds the hooks, calls ProcessAsync, and handles cancellation/errors.
    /// Returns the roleContinuationTriggered flag (always false here; set later in finalization).
    /// </summary>
    private async Task<bool> ExecuteConversationTurnAsync(
        ChatSessionState session,
        string userMessage,
        CancellationTokenSource generationCts)
    {
        AutomatonDebug.Log($"[ChatFlow] Enter {nameof(ExecuteConversationTurnAsync)}");
        try
        {
            var processor = _serviceProvider?.GetRequiredService<ConversationTurnProcessor>()
                ?? throw new InvalidOperationException("Conversation turn processor is not available.");

            var bufferedAssistantText = new StringBuilder();
            ChatMessage? streamingMessage = null;

            var hooks = BuildConversationTurnHooks(session, bufferedAssistantText, streamingMessage);

            await processor.ProcessAsync(
                session.Context!,
                hooks,
                generationCts.Token);

            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(ExecuteConversationTurnAsync)} -> false (normal)");
            return false;
        }
        catch (OperationCanceledException) when (generationCts.IsCancellationRequested)
        {
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(ExecuteConversationTurnAsync)} -> false (cancelled)");
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                AutomatonDebug.Log($"[UIUPDATE] Appending cancelled message");
                session.Messages.Add(ChatMessage.SystemMessage("LLM generation cancelled."));
                if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                    OnRequestScrollToBottom();
            });
            return false;
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"[ChatFlow] Exit {nameof(ExecuteConversationTurnAsync)} -> false (exception: {ex.Message})");
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                var msg = $"Error: {ex.Message}\n\n--- Stack Trace ---\n{ex.StackTrace}";
                AutomatonDebug.Log($"[UIUPDATE] Appending error: {msg}");
                session.Messages.Add(ChatMessage.ErrorMessage(msg));
            });
            return false;
        }
    }

    /// <summary>Constructs the turn-processor hooks that wire streaming, compaction, tool events, and retry logic to the UI.</summary>
    private ConversationTurnProcessorHooks BuildConversationTurnHooks(
        ChatSessionState session,
        StringBuilder bufferedAssistantText,
        ChatMessage? streamingMessage)
    {
        AutomatonDebug.Log($"[ChatFlow] Enter {nameof(BuildConversationTurnHooks)}");
        // Capture in local so lambdas can close over it (ref parameters can't be captured by lambdas)
        var sm = streamingMessage;
        var acceptStreamingDeltas = true;

        var hooks = new ConversationTurnProcessorHooks
        {
            // High enough for a real agentic task - inspect, edit, verify, repeat - and low
            // enough that a model going in circles is stopped while the user still has a
            // conversation left. The old 8000 was not a limit: a model repeating one tool
            // call reached it only after the context had been compacted away hundreds of
            // times, so the turn was worthless long before the loop ended.
            MaxToolRoundTripsPerUserMessage = 80,

            BeforeRoundTripAsync = async (toolContext, _, token) =>
            {
                var shouldCompact = ShouldRunCompaction(toolContext);
                if (!shouldCompact || !ReferenceEquals(session, _currentChatSession))
                    return;

                BeginCompactionNotificationDialog();
                var compaction = await CompactContextToFitIfNeededAsync(toolContext, cancellationToken: token);
                if (!compaction.Applied)
                {
                    // Nothing was compacted, so no completion dialog will follow —
                    // close the spinner instead of leaving it up for the rest of
                    // the turn (every other caller of Begin… does the same).
                    Avalonia.Threading.Dispatcher.UIThread.Post(CloseCompactionNotification);
                    return;
                }

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    UpdateSessionContextUsage(session);
                    if (ReferenceEquals(session, _currentChatSession))
                        ShowCompactionNotificationDialog(compaction.StartingTokens, compaction.FinalTokens, compaction.TriggerTokens, compaction.LimitTokens);
                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                        OnRequestScrollToBottom();
                });
            },

            CreateAssistantMessageId = () => Guid.NewGuid().ToString(),

            OnTextDelta = CreateStreamingDeltaHandler(bufferedAssistantText, delta =>
            {
                var assistantMessage = GetOrCreateStreamingAssistantUiMessage(session, ref sm);
                assistantMessage.AppendStreamingContent(delta);
                OnLiveVoiceReplyText(session, delta);
                // Once per drained batch, not once per token: the handler already coalesces
                // deltas, so this rides that throttle rather than adding one of its own.
                UpdateStreamingContextUsage(session);
                if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                    OnRequestScrollToBottom();
            }, () => acceptStreamingDeltas),

            GenerateResponseAsync = (messages, toolSchemas, textDeltaCallback, token) =>
                GenerateResponseWithRetryAsync(session, messages, toolSchemas, textDeltaCallback, token),

            AfterAssistantResponse = response =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    acceptStreamingDeltas = false;
                    FinalizeStreamingAssistantUiMessage(session, response, bufferedAssistantText, ref sm);
                });
            },

            OnStreamingLoopAborted = (_, diagnosis) =>
            {
                // The partial message stays on screen (AfterAssistantResponse has
                // already finalized it); this only tells the user why it stops
                // mid-thought instead of leaving it looking like a dropped stream.
                SystemEvents.RaiseConversationStreamEvent(new ConversationStreamEventInfo(
                    GetConversationStateId(session),
                    new RemoteConversationStreamEvent
                    {
                        Kind = "streaming_loop_aborted",
                        ErrorMessage = $"The model was repeating itself and was stopped mid-response ({diagnosis}). Retrying with a different approach."
                    }));
            },

            OnAssistantResponseRejected = (_, _) =>
            {
                SystemEvents.RaiseConversationStreamEvent(new ConversationStreamEventInfo(
                    GetConversationStateId(session),
                    new RemoteConversationStreamEvent
                    {
                        Kind = "assistant_response_rejected"
                    }));

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    RemoveRejectedStreamingAssistantUiMessage(session, bufferedAssistantText, ref sm);
                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                        OnRequestScrollToBottom();
                });
            },

            OnToolProgress = (toolCall, text) =>
            {
                var progressEvent = new RemoteConversationStreamEvent
                {
                    Kind = "tool_progress",
                    ToolName = toolCall.Tool,
                    ErrorMessage = text
                };
                SystemEvents.RaiseConversationStreamEvent(new ConversationStreamEventInfo(
                    GetConversationStateId(session),
                    progressEvent));

                var progressText = StreamEventDescriber.Describe(progressEvent);
                AutomatonDebug.Log($"MainWindowViewModel.OnToolProgress: session={session.Key}, tool={toolCall.Tool}, {progressText}");
                Avalonia.Threading.Dispatcher.UIThread.Post(() => UpdateSessionStatus(session, progressText, true));
            },

            OnToolCallStarting = toolCall =>
            {
                SystemEvents.RaiseConversationStreamEvent(new ConversationStreamEventInfo(
                    GetConversationStateId(session),
                    new RemoteConversationStreamEvent
                    {
                        Kind = "tool_call_started",
                        ToolName = toolCall.Tool,
                        ToolArguments = ConversationMessageFactory.DeserializeToolArgumentsSafely(toolCall.Arguments)
                    }));

                var toolEntry = CreateToolCallActivityEntry(
                    toolCall.Tool,
                    ConversationMessageFactory.DeserializeToolArgumentsSafely(toolCall.Arguments));
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    AddToolActivityEntry(session, toolEntry);
                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                        OnRequestScrollToBottom();
                });
            },

            TransformToolResultForContext = result => new ToolResult
            {
                Title = result.Title,
                Output = ToolResultContextSanitizer.SanitizeForConversation(null, result).Output,
                Metadata = result.Metadata
            },

            OnToolCallCompleted = (toolCall, result) =>
            {
                SystemEvents.RaiseConversationStreamEvent(new ConversationStreamEventInfo(
                    GetConversationStateId(session),
                    new RemoteConversationStreamEvent
                    {
                        Kind = "tool_call_completed",
                        ToolName = toolCall.Tool,
                        ToolResult = result
                    }));

                ApplyMusicPlaybackRequest(toolCall.Tool, result);
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    AddToolActivityEntry(session, CreateToolResultActivityEntry(toolCall.Tool, result));
                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                        OnRequestScrollToBottom();
                });
            },

            OnToolImageMessage = (toolCall, imageMessage) =>
            {
                // The model gets this image through imageMessage, which the turn
                // processor has already added to the context. This branch only
                // mirrors it into the visible transcript so the operator can watch a
                // grid descent happen rather than infer it from tool arguments.
                var views = imageMessage.Attachments
                    .Select(attachment => new ChatAttachmentViewModel(attachment))
                    .ToList();

                if (views.Count == 0)
                {
                    return;
                }

                AutomatonDebug.Log($"[UIUPDATE] Showing {views.Count} image(s) returned by tool {toolCall.Tool}");

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    session.Messages.Add(ChatMessage.ToolImageMessage(toolCall.Tool, views));
                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                        OnRequestScrollToBottom();
                });
            },

            CreateToolErrorContent = ex => $"Error: {ex.Message}",

            OnToolCallFailed = (_, ex) =>
            {
                SystemEvents.RaiseConversationStreamEvent(new ConversationStreamEventInfo(
                    GetConversationStateId(session),
                    new RemoteConversationStreamEvent
                    {
                        Kind = "tool_call_failed",
                        ErrorMessage = ex.Message
                    }));

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    var msg = $"Tool error: {ex.Message}\n\n--- Stack Trace ---\n{ex.StackTrace}";
                    AutomatonDebug.Log($"[UIUPDATE] Appending tool error: {msg}");
                    session.Messages.Add(ChatMessage.ErrorMessage(msg));
                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                        OnRequestScrollToBottom();
                });
            },

            OnTurnIncomplete = reason =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    AutomatonDebug.Log($"[UIUPDATE] Appending incomplete-turn message: {reason}");
                    session.Messages.Add(ChatMessage.SystemMessage(reason));
                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                        OnRequestScrollToBottom();
                });
            },

            OnContextOverflow = (promptTokens, contextSize) =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    var reason = $"The request was {promptTokens} tokens but the model's context window is {contextSize}. Compacting the conversation and resending.";
                    AutomatonDebug.Log($"[UIUPDATE] Appending context-overflow message: {reason}");
                    session.Messages.Add(ChatMessage.SystemMessage(reason));
                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                        OnRequestScrollToBottom();
                });
            },

            // The provider rejected the payload as too large, so compaction must
            // run regardless of what the local estimate thinks — force: true.
            // ShouldRunCompaction is deliberately bypassed: its whole basis is the
            // estimate that just proved to be wrong.
            ForceCompactAsync = async (toolContext, token) =>
            {
                AutomatonDebug.Log($"[ChatFlow] ForceCompactAsync: compacting after provider context overflow");
                var compaction = await CompactContextToFitIfNeededAsync(toolContext, force: true, cancellationToken: token);

                Avalonia.Threading.Dispatcher.UIThread.Post(() => UpdateSessionContextUsage(session));

                AutomatonDebug.Log($"[ChatFlow] ForceCompactAsync: applied={compaction.Applied}, {compaction.StartingTokens} -> {compaction.FinalTokens} tokens over {compaction.Passes} pass(es)");
                return compaction.Applied;
            }
        };

        AutomatonDebug.Log($"[ChatFlow] Exit {nameof(BuildConversationTurnHooks)}");
        return hooks;
    }

    /// <summary>Calls the AI provider with retry logic for transient HTTP errors.</summary>
    private async Task<AIResponse?> GenerateResponseWithRetryAsync(
        ChatSessionState session,
        List<Message> messages,
        Dictionary<string, JsonSchema>? toolSchemas,
        Action<string>? textDeltaCallback,
        CancellationToken token)
    {
        AutomatonDebug.Log($"[ChatFlow] Enter {nameof(GenerateResponseWithRetryAsync)}");
        const int delayMs = 2000;

        for (var attempt = 0; !token.IsCancellationRequested; attempt++)
        {
            try
            {
                var response = await _aiProvider!.GenerateResponseAsync(
                    messages,
                    toolSchemas ?? new(),
                    model: _llmConfig?.Model ?? "unknown",
                    temperature: _llmConfig?.Temperature ?? 0.7,
                    maxTokens: _llmConfig?.MaxTokens ?? 4096,
                    cancellationToken: token,
                    textDeltaCallback: textDeltaCallback);
                AutomatonDebug.Log($"[ChatFlow] Exit {nameof(GenerateResponseWithRetryAsync)} -> response obtained (attempt {attempt})");
                return response;
            }
            catch (HttpRequestException ex)
            {
                var attemptNumber = attempt + 1;
                var reason = ex.Message;
                AutomatonDebug.LogError($"[ChatFlow] {nameof(GenerateResponseWithRetryAsync)} retry attempt={attemptNumber} reason={reason}");
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    var retryMsg = $"Llama.cpp server request failed (attempt {attemptNumber}): {reason} Retrying in {delayMs / 1000}s... (click Stop to cancel)";
                    AutomatonDebug.LogError($"[UIUPDATE] Appending retry message: {retryMsg}");
                    session.Messages.Add(ChatMessage.SystemMessage(retryMsg));
                    if (ReferenceEquals(session, _currentChatSession) && IsAtBottom)
                        OnRequestScrollToBottom();
                });
                // Cancellation during the delay throws OperationCanceledException, which
                // propagates up to the outer cancellation handler — this is the Stop path.
                await Task.Delay(delayMs, token);
            }
        }

        AutomatonDebug.Log($"[ChatFlow] Exit {nameof(GenerateResponseWithRetryAsync)} -> null (cancelled)");
        return null;
    }

    // ══════════════════════════════════════════════
    // Finalization (original finally block)
    // ══════════════════════════════════════════════

    /// <summary>
    /// Always runs after the turn. Cleans up state, saves, speaks TTS, runs roles,
    /// processes the queue, and injects the automaton prompt.
    /// </summary>
    private async Task FinalizeTurnAsync(
        ChatSessionState session,
        string userMessage,
        bool roleContinuationTriggered)
    {
        AutomatonDebug.Log($"[ChatFlow] Enter {nameof(FinalizeTurnAsync)}");
        // Keep GenerationCancellation set through the first save so the local
        // saved-state event does not replay this same in-flight turn back into
        // the UI and replace the streaming/tool-call bubble.
        session.Context!.CancellationToken = CancellationToken.None;
        UpdateSessionContextUsage(session);

        // ── persist ──
        await SaveStateAfterMessageAsync(session);

        // ── cleanup ──
        session.GenerationCancellation = null;
        if (ReferenceEquals(session, _currentChatSession))
            _generationCancellation = null;
        RefreshSendCommandState();

        // ── TTS ──
        AutomatonDebug.Log($"[TTS] Check: session is current? {ReferenceEquals(session, _currentChatSession)}, currentChatSession null? {_currentChatSession == null}");
        if (ReferenceEquals(session, _currentChatSession))
        {
            AutomatonDebug.Log("[TTS] Calling SpeakAssistantResponseAsync...");
            await SpeakAssistantResponseAsync(session);
        }

        // ── roles ──
        var triggered = roleContinuationTriggered;
        UpdateSessionStatus(session, "Roles running", true);
        var roleResponseCount = await RunConfiguredRolesAsync(session, userMessage, isAutomationTurn: false);
        UpdateSessionContextUsage(session);
        await SaveStateAfterMessageAsync(session);

        if (roleResponseCount > 0)
        {
            triggered = true;
            await ContinueFromRoleFeedbackAsync(session);
        }

        // ── post-role state ──
        if (!triggered)
        {
            UpdateSessionStatus(session, "Ready", false);
            RefreshSendCommandState();
        }

        // ── completion event ──
        if (!triggered && ReferenceEquals(session, _currentChatSession))
            ProcessingCompleted?.Invoke(this, EventArgs.Empty);

        // ── automaton prompt injection ──
        if (!triggered && ReferenceEquals(session, _currentChatSession))
            await TryInjectAutomatonPromptAsync();

        // ── dream prompt injection (mutex with Auto so at most one fires) ──
        if (!triggered && ReferenceEquals(session, _currentChatSession))
            await TryInjectDreamPromptAsync();

        // ── process queued messages ──
        if (!triggered)
            await ProcessQueueAfterCompletionAsync(session);

        AutomatonDebug.Log($"[ChatFlow] Exit {nameof(FinalizeTurnAsync)}");
    }

    /// <summary>Refreshes CanSend/CanStop/IsInputEnabled property and command bindings.</summary>
    private void RefreshSendCommandState()
    {
        AutomatonDebug.Log($"[ChatFlow] Enter {nameof(RefreshSendCommandState)}");
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(IsInputEnabled));
        OnPropertyChanged(nameof(CanStopGeneration));
        _sendMessageCommand?.NotifyCanExecuteChanged();
        _stopGenerationCommand?.NotifyCanExecuteChanged();
        AutomatonDebug.Log($"[ChatFlow] Exit {nameof(RefreshSendCommandState)}");
    }
    private void StopGeneration()
    {
        // Every branch below logs. Stop is the one control whose failure is invisible from
        // the outside - the tool count simply keeps climbing - so which branch ran, which
        // token source was found and what state it was in has to be on the record.
        var sessionKey = _currentChatSession?.Key ?? "(no current session)";
        AutomatonDebug.LogWarning(
            $"[STOP] StopGeneration: Entry - sessionKey={sessionKey}, isRemote={_currentChatSession?.IsRemoteConversation}, hasSessionCts={_currentChatSession?.GenerationCancellation != null}, hasViewModelCts={_generationCancellation != null}, isProcessing={IsProcessing}");

        // Remote chat: the LLM is running on another device. The primary stop is the local
        // CTS: cancelling it makes RemoteSessionService.QueryWithStreamingAsync emit a
        // "session_cancel" envelope keyed by the envelope.Id of the session_input that was
        // sent, and the host (desktop OR headless) cancels the CTS that is actually driving
        // the LLM. A conversation_stop (keyed by stateId) is also sent as a redundant
        // fallback for desktop hosts, which subscribe to the ConversationStopRequested event.
        if (_currentChatSession?.IsRemoteConversation == true)
        {
            var remoteStateId = GetConversationStateId(_currentChatSession);
            if (string.IsNullOrWhiteSpace(remoteStateId))
            {
                AutomatonDebug.LogWarning("[REMOTE_STOP] StopGeneration: remote session has no stateId, cannot send stop");
                return;
            }

            StatusText = "Cancelling...";
            _currentChatSession.UserCancellationRequested = true;

            var remoteGenerationCancellation = _currentChatSession.GenerationCancellation ?? _generationCancellation;
            if (remoteGenerationCancellation == null)
            {
                AutomatonDebug.LogWarning($"[REMOTE_STOP] StopGeneration: no local CTS found (sessionKey={sessionKey}); relying on conversation_stop fallback for stateId={remoteStateId}");
            }
            else if (remoteGenerationCancellation.IsCancellationRequested)
            {
                AutomatonDebug.LogWarning($"[REMOTE_STOP] StopGeneration: local CTS already cancelled (sessionKey={sessionKey}); relying on conversation_stop fallback for stateId={remoteStateId}");
            }
            else
            {
                try
                {
                    AutomatonDebug.LogWarning($"[REMOTE_STOP] StopGeneration: cancelling local CTS to trigger session_cancel (sessionKey={sessionKey}, stateId={remoteStateId}, ctsId={remoteGenerationCancellation.GetHashCode()})");
                    remoteGenerationCancellation.Cancel();
                    AutomatonDebug.LogWarning($"[REMOTE_STOP] StopGeneration: local CTS cancelled; session_cancel emission is now in flight (stateId={remoteStateId})");
                }
                catch (ObjectDisposedException)
                {
                    AutomatonDebug.LogWarning($"[REMOTE_STOP] StopGeneration: local CTS was already disposed (sessionKey={sessionKey}); relying on conversation_stop fallback for stateId={remoteStateId}");
                }
            }

            // Redundant fallback for desktop hosts, which also subscribe to the
            // ConversationStopRequested event and cancel their own local CTS. Harmless on
            // headless hosts (no subscriber). Kept so a desktop peer is stopped even if the
            // session_cancel path has an edge case.
            AutomatonDebug.LogWarning($"[REMOTE_STOP] StopGeneration: sending conversation_stop fallback for stateId={remoteStateId} device={_currentChatSession.RemoteDevice?.DeviceId}");
            _remoteSessionService.SendConversationStop(remoteStateId);

            OnPropertyChanged(nameof(CanStopGeneration));
            _stopGenerationCommand?.NotifyCanExecuteChanged();
            AutomatonDebug.LogWarning($"[REMOTE_STOP] StopGeneration: Exit - stop issued for stateId={remoteStateId} (sessionKey={sessionKey})");
            return;
        }

        var generationCancellation = _currentChatSession?.GenerationCancellation ?? _generationCancellation;
        var cancellationSource = _currentChatSession?.GenerationCancellation != null
            ? "session"
            : _generationCancellation != null ? "viewModel" : "none";

        if (generationCancellation == null)
        {
            // Nothing to cancel that this view model knows about, yet the user is pressing
            // Stop - so something is generating under a token source we cannot see from
            // here. Previously this returned in silence.
            AutomatonDebug.LogError(
                $"[STOP] StopGeneration: Exit - NO cancellation token source found (sessionKey={sessionKey}, isProcessing={IsProcessing}). Nothing was cancelled.");
            return;
        }

        if (generationCancellation.IsCancellationRequested)
        {
            // Already cancelled and still running: the token was set but the work is not
            // observing it. Pressing Stop again cannot help, so say so plainly.
            AutomatonDebug.LogError(
                $"[STOP] StopGeneration: Exit - token source ({cancellationSource}) was ALREADY cancelled and generation is still running (sessionKey={sessionKey}, isProcessing={IsProcessing}).");
            return;
        }

        StatusText = "Cancelling...";
        if (_currentChatSession != null)
        {
            _currentChatSession.UserCancellationRequested = true;
        }

        generationCancellation.Cancel();
        AutomatonDebug.LogWarning(
            $"[STOP] StopGeneration: Exit - cancelled token source ({cancellationSource}) for sessionKey={sessionKey}");

        OnPropertyChanged(nameof(CanStopGeneration));
        _stopGenerationCommand?.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Cancels all pending operations and saves current conversation state before shutdown.
    /// This ensures no messages are lost when the application exits.
    /// </summary>
    private void CancelAllPendingOperations()
    {
        AutomatonDebug.Log("CancelAllPendingOperations: Entry - cancelling pending operations before exit");

        // Cancel any ongoing generation
        var generationCancellation = _currentChatSession?.GenerationCancellation ?? _generationCancellation;
        if (generationCancellation is { IsCancellationRequested: false })
        {
            generationCancellation.Cancel();
            AutomatonDebug.Log("CancelAllPendingOperations: Generation cancelled");
        }

        // Save current conversation state if we have a session
        if (_currentChatSession != null)
        {
            try
            {
                // Synchronously save the current state before exit
                // Fire and forget but with a small wait to allow the save to start
                var saveTask = SaveConversationStateAsync(_currentChatSession);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await saveTask.WaitAsync(TimeSpan.FromSeconds(2));
                        AutomatonDebug.Log("CancelAllPendingOperations: Conversation state saved successfully");
                    }
                    catch (TimeoutException)
                    {
                        AutomatonDebug.LogWarning("CancelAllPendingOperations: Save timed out, proceeding with exit");
                    }
                    catch (Exception ex)
                    {
                        AutomatonDebug.LogError($"CancelAllPendingOperations: Save failed: {ex.Message}");
                    }
                });
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"CancelAllPendingOperations: Failed to initiate save: {ex.Message}");
            }
        }

        AutomatonDebug.Log("CancelAllPendingOperations: Exit");
    }



    private void StopTts()
    {
        _textToSpeechService?.Stop();
        IsTtsSpeaking = false;
        AutomatonDebug.Log("[TTS] Stopped");
    }

    private void ClearInput()
    {
        InputText = string.Empty;
        // Clear empties the composer, and staged attachments are part of it - leaving
        // them behind means the next message silently carries files the user discarded.
        ClearAttachments();
        AutomatonDebug.Log("[MainWindowViewModel] Input cleared");
    }

    /// <summary>
    /// Clears the conversation messages (same as /clear command), after confirmation.
    /// </summary>
    private async void ClearConversation()
    {
        var session = _currentChatSession;
        if (session == null)
        {
            return;
        }

        // One click archives the whole conversation, from a button a short distance from the
        // one that clears only the composer. Ask first, and name the chat that is at stake.
        var messageCount = session.Context?.Messages?.Count ?? session.Messages.Count;
        AutomatonDebug.Log($"[MainWindowViewModel] Enter {nameof(ClearConversation)} - sessionKey={session.Key}, messages={messageCount}");

        var confirmed = await ConfirmClearChatAsync(ActiveThreadName, messageCount);
        if (!confirmed)
        {
            AutomatonDebug.Log($"[MainWindowViewModel] Exit {nameof(ClearConversation)} - declined");
            return;
        }

        await ClearConversationConfirmedAsync(session);
    }

    /// <summary>
    /// Clears <paramref name="session"/> with the confirmation already given.
    /// </summary>
    /// <remarks>
    /// Split out from <see cref="ClearConversation"/> so a caller that has
    /// already asked - the WebUI, which asks in the browser - does not raise a
    /// second prompt on the desktop. Someone clearing a chat from their phone
    /// must not need to walk to the desktop to confirm it, and a dialog opening
    /// on an unattended machine is worse than useless.
    /// </remarks>
    internal async Task ClearConversationConfirmedAsync(ChatSessionState session)
    {
        if (_serviceProvider != null)
        {
            try
            {
                var remoteSessionService = _serviceProvider.GetRequiredService<RemoteSessionService>();
                var target = GetConversationRoute(session);
                var result = await remoteSessionService.QueryAsync(
                    target.DeviceId,
                    target.DeviceName,
                    new SessionInputBody
                    {
                        Kind = SessionInputBody.KindConversationClear,
                        StateId = GetConversationStateId(session),
                        DisplayName = GetConversationDisplayName(session)
                    },
                    recordInSession: false);

                if (!result.Success)
                {
                    AddSystemMessage(result.Output);
                    return;
                }

                session.IsLoaded = false;
                ClearQueuedInputs(session);
                ResetRemotePagingState(session);
                ResetConversationScrollState(session);
                session.Messages.Clear();
                if (session.Context != null)
                {
                    var preservedSystemMessage = session.Context.Messages.FirstOrDefault(m => m.Role == "system");
                    session.Context.Messages = [];
                    if (preservedSystemMessage != null)
                    {
                        session.Context.Messages.Add(preservedSystemMessage);
                    }

                    session.Context.MessageId = Guid.NewGuid().ToString();
                }

                // Nothing left to report on until the next turn, so drop back to the local
                // estimate rather than leaving the pre-clear figure on screen.
                AutomatonDebug.Log($"[ContextUsage] {session.Key}: conversation cleared, reverting to the local estimate");
                session.ContextUsageFromHost = false;
                session.LastLoggedContextUsage = null;

                Messages.Clear();
                AutomatonDebug.Log($"[UIUPDATE] Appending conversation cleared message");
                Messages.Add(ChatMessage.SystemMessage("Conversation cleared"));
                OnRequestScrollToBottom();
                UpdateSessionContextUsage(session);
                return;
            }
            catch (Exception ex)
            {
                AddSystemMessage($"Failed to clear conversation: {ex.Message}");
                return;
            }
        }

        if (session.Context == null && _context == null)
        {
            AddSystemMessage("Context not available");
            return;
        }

        var context = session.Context ?? _context;
        if (context == null) return;

        InputText = string.Empty;

        ClearQueuedInputs(session);

        // Keep only the system message
        var systemMessage = context.Messages.FirstOrDefault(m => m.Role == "system");
        context.Messages = new List<Message>();
        if (systemMessage != null)
        {
            context.Messages.Add(systemMessage);
        }

        // Generate new MessageId
        context.MessageId = Guid.NewGuid().ToString();
        AutomatonDebug.Log($"[ContextUsage] {session.Key}: conversation cleared, reverting to the local estimate");
        session.ContextUsageFromHost = false;
        session.LastLoggedContextUsage = null;

        // Clear UI messages
        ResetRemotePagingState(session);
        ResetConversationScrollState(session);
        Messages.Clear();
        AutomatonDebug.Log($"[UIUPDATE] Appending conversation cleared message");
        Messages.Add(ChatMessage.SystemMessage("Conversation cleared"));
        OnRequestScrollToBottom();

        UpdateContextUsage();
        AutomatonDebug.Log("[MainWindowViewModel] Conversation cleared");
    }


}
