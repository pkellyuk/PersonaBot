using System.Text.Json;
using System.Text;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Guests;
using Automaton.Core.Streaming;

namespace Automaton.AI.Services;

public sealed class RemoteConversationService : IRemoteConversationInteractions
{
    private readonly ConversationTurnProcessor _conversationTurnProcessor;
    private readonly ConversationCompressionSettings _compressionSettings;
    private readonly Automaton.AI.Interfaces.IProviderFactory _providerFactory;
    private readonly AppConfig _appConfig;
    private readonly IConfigService? _configService;
    private readonly LlmConfig _llmConfig;
    private readonly int _maxToolRoundTripsPerUserMessage;
    private readonly int _maxRoundTripBudgetRefills;
    private readonly bool _enforceToolUseGrounding;
    private readonly Func<ToolContext, Dictionary<string, JsonSchema>, Dictionary<string, JsonSchema>>? _filterToolSchemas;
    private readonly Func<ToolContext, HostedConversationTurnBinding, IDisposable?>? _bindTurn;

    /// <summary>
    /// Optional callback for tool permission requests.
    /// When set, ASK mode will invoke this callback instead of throwing.
    /// When null, ASK mode falls back to throwing (remote clients without UI).
    /// </summary>
    public Func<PermissionRequest, Task>? AskPermissionCallback { get; set; }

    /// <summary>
    /// Optional callback for interactive questions from tools.
    /// When null, the question tool will return an error.
    /// </summary>
    public Func<QuestionRequest, Task<QuestionResponse>>? AskQuestionCallback { get; set; }

    /// <summary>
    /// Optional callback for UI status messages during tool execution.
    /// When null, UI messages are silently dropped.
    /// </summary>
    /// <summary>
    /// Receives a tool's notices ("Background job started: ...") with the id of the
    /// conversation the tool ran for. This service runs every chat's turns; without the id the
    /// only place a listener could put a notice was the chat on screen, so one chat's
    /// background jobs and errors turned up in whichever chat was being looked at.
    /// </summary>
    public Action<string, UIMessage>? UIMessageCallback { get; set; }

    // Preserve the original CLR signature for hosts compiled before the optional
    // turn-binding hook was added. Their behavior still uses a null hook.
    public RemoteConversationService(ConversationTurnProcessor conversationTurnProcessor,
        ConversationCompressionSettings compressionSettings, Automaton.AI.Interfaces.IProviderFactory providerFactory,
        AppConfig appConfig, LlmConfig llmConfig, int maxToolRoundTripsPerUserMessage, int maxRoundTripBudgetRefills,
        bool enforceToolUseGrounding, Func<ToolContext, Dictionary<string, JsonSchema>, Dictionary<string, JsonSchema>>? filterToolSchemas,
        IConfigService? configService)
        : this(conversationTurnProcessor, compressionSettings, providerFactory, appConfig, llmConfig,
            maxToolRoundTripsPerUserMessage, maxRoundTripBudgetRefills, enforceToolUseGrounding, filterToolSchemas, configService, null) { }

    public RemoteConversationService(
        ConversationTurnProcessor conversationTurnProcessor,
        ConversationCompressionSettings compressionSettings,
        Automaton.AI.Interfaces.IProviderFactory providerFactory,
        AppConfig appConfig,
        LlmConfig llmConfig,
        // Callers set their own budget and they do not agree: ChatFlow uses 80, the CLI
        // 80, and the Director deliberately passes 8. This default only applies to a
        // caller that names none, and is a ceiling on a runaway rather than a target - the
        // old 64 silently ended long autonomous tasks mid-way.
        //
        // Note this bounds one ProcessAsync call, not one user message: RunConfiguredRolesAsync
        // runs a second continuation turn with these same hooks, which starts a fresh budget.
        int maxToolRoundTripsPerUserMessage = 80,
        // How many times that budget may be refilled when it runs out while the model is
        // still calling tools. A caller whose small budget is a deliberate leash rather
        // than a runaway guard passes 0.
        int maxRoundTripBudgetRefills = 12,
        bool enforceToolUseGrounding = true,
        Func<ToolContext, Dictionary<string, JsonSchema>, Dictionary<string, JsonSchema>>? filterToolSchemas = null,
        IConfigService? configService = null,
        Func<ToolContext, HostedConversationTurnBinding, IDisposable?>? bindTurn = null)
    {
        AutomatonDebug.Log("RemoteConversationService: Constructor entry");
        _conversationTurnProcessor = conversationTurnProcessor;
        _compressionSettings = compressionSettings;
        _providerFactory = providerFactory;
        _appConfig = appConfig;
        _configService = configService;
        _llmConfig = llmConfig;
        _maxToolRoundTripsPerUserMessage = Math.Max(1, maxToolRoundTripsPerUserMessage);
        _maxRoundTripBudgetRefills = Math.Max(0, maxRoundTripBudgetRefills);
        _enforceToolUseGrounding = enforceToolUseGrounding;
        _filterToolSchemas = filterToolSchemas;
        _bindTurn = bindTurn;
        AutomatonDebug.Log("RemoteConversationService: Constructor exit");
    }

    public async Task<RemoteConversationTranscript> SendMessageAsync(
        string stateId,
        string displayName,
        string fallbackWorkingDirectory,
        string userMessage,
        CancellationToken cancellationToken = default)
    {
        return await SendMessageWithStreamingAsync(
            stateId,
            displayName,
            fallbackWorkingDirectory,
            userMessage,
            onTextDelta: null,
            onStreamEvent: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(
        string stateId,
        string displayName,
        string fallbackWorkingDirectory,
        string userMessage,
        Action<string>? onTextDelta = null,
        Action<RemoteConversationStreamEvent>? onStreamEvent = null,
        Func<PermissionRequest, Task>? askPermission = null,
        Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null,
        string? calendarTaskId = null,
        RawStreamRecorder? rawStreamRecorder = null,
        IReadOnlyList<ChatAttachment>? attachments = null,
        CancellationToken cancellationToken = default)
        => SendMessageCoreAsync(stateId, displayName, fallbackWorkingDirectory, userMessage, onTextDelta, onStreamEvent,
            askPermission, askQuestion, calendarTaskId, rawStreamRecorder, attachments, null, cancellationToken);

    public Task<RemoteConversationTranscript> SendMessageWithCancellableInteractionsAsync(
        string stateId, string displayName, string fallbackWorkingDirectory, string userMessage,
        RemoteConversationInteractions interactions,
        Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null,
        string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null,
        IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default)
        => SendMessageCoreAsync(stateId, displayName, fallbackWorkingDirectory, userMessage, onTextDelta, onStreamEvent,
            request => interactions.Permission(request, cancellationToken), request => interactions.Question(request, cancellationToken),
            calendarTaskId, rawStreamRecorder, attachments, interactions, cancellationToken);

    private Task<RemoteConversationTranscript> SendMessageCoreAsync(
        string stateId, string displayName, string fallbackWorkingDirectory, string userMessage,
        Action<string>? onTextDelta, Action<RemoteConversationStreamEvent>? onStreamEvent,
        Func<PermissionRequest, Task>? askPermission, Func<QuestionRequest, Task<QuestionResponse>>? askQuestion,
        string? calendarTaskId, RawStreamRecorder? rawStreamRecorder, IReadOnlyList<ChatAttachment>? attachments,
        RemoteConversationInteractions? interactions, CancellationToken cancellationToken)
    {
        return RunConversationAsync(stateId, displayName, fallbackWorkingDirectory, userMessage, onTextDelta, onStreamEvent,
            askPermission, askQuestion, calendarTaskId, rawStreamRecorder, attachments, rolesNow: null, interactions, guest: null, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RemoteConversationTranscript> SendGuestMessageAsync(
        string stateId,
        string displayName,
        string fallbackWorkingDirectory,
        GuestTurn guest,
        string guestMessage,
        Action<string>? onTextDelta = null,
        Action<RemoteConversationStreamEvent>? onStreamEvent = null,
        CancellationToken cancellationToken = default)
    {
        if (guest == null)
        {
            throw new ArgumentNullException(nameof(guest));
        }

        if (string.IsNullOrWhiteSpace(guest.GuestName))
        {
            throw new ArgumentException("A guest turn needs the guest's name.", nameof(guest));
        }

        AutomatonDebug.Log($"RemoteConversationService.SendGuestMessageAsync: Entry - stateId={stateId}, guest='{guest.GuestName}', invite={guest.InviteId}, length={guestMessage?.Length ?? 0}");

        // No permission or question callbacks, no attachments, no calendar task, no raw
        // recorder and no interactions: a guest's turn has nothing to ask anyone about.
        return RunConversationAsync(stateId, displayName, fallbackWorkingDirectory, guestMessage ?? string.Empty, onTextDelta, onStreamEvent,
            askPermission: null, askQuestion: null, calendarTaskId: null, rawStreamRecorder: null, attachments: null,
            rolesNow: null, interactions: null, guest, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Automaton.Core.Services.GroupChat.GroupTurnResult> RunGroupTurnAsync(
        Automaton.Core.Services.GroupChat.GroupTurnRequest request,
        Action<string>? onTextDelta = null,
        Action<RemoteConversationStreamEvent>? onStreamEvent = null,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (request.Messages == null || request.Messages.Count == 0)
        {
            throw new ArgumentException("A group turn needs its request messages.", nameof(request));
        }

        if (request.Turn == null)
        {
            throw new ArgumentException("A group turn needs its GroupTurn.", nameof(request));
        }

        AutomatonDebug.Log($"[GROUPCHAT] RemoteConversationService.RunGroupTurnAsync: Entry - member={request.MemberName}, group={request.GroupId}, model={request.ProviderKey}:{request.ModelId}, messages={request.Messages.Count}, mayPass={request.Turn.MayPass}");

        // A member's own model, never another: like a role, a member whose provider is gone is
        // skipped (the caller posts why) rather than quietly answered by a different model.
        var config = CurrentConfig;
        var resolution = ConversationModelResolver.Resolve(config, request.ProviderKey, request.ModelId);
        if (resolution.Substituted)
        {
            AutomatonDebug.LogWarning($"[GROUPCHAT] RemoteConversationService.RunGroupTurnAsync: Exit - {request.MemberName}'s model is unavailable: {resolution.SubstitutionReason}");
            throw new InvalidOperationException($"{request.MemberName}'s model {request.ProviderKey}:{request.ModelId} is not available ({resolution.SubstitutionReason}).");
        }

        var effectiveConfig = ReasoningEffortSettings.ApplyTo(resolution.ProviderConfig, request.ReasoningEffort);
        var provider = _providerFactory.CreateProvider(resolution.ProviderKey, effectiveConfig);
        var maxOutput = effectiveConfig.MaxOutputTokens ?? _llmConfig.MaxTokens;

        // Copies: the processor appends to the list, and the caller's request stays as built.
        var messages = request.Messages
            .Select(message => new Message { Id = message.Id, Role = message.Role, Content = message.Content })
            .ToList();
        var firstNew = messages.Count;

        var toolContext = new ToolContext
        {
            SessionId = $"group-{request.GroupId}-{request.MemberId}",
            MessageId = Guid.NewGuid().ToString(),
            Agent = "group-chat",
            Directory = request.Directory,
            Worktree = request.Directory,
            IsCloudModel = resolution.ProviderConfig?.IsCloud == true,
            CancellationToken = cancellationToken,
            Messages = messages,
            // Only allowlisted read-only tools can run on this turn, and there is nobody at a
            // prompt to ask, so what reaches a permission check is allowed - and logged.
            AskPermissionCallback = permission =>
            {
                AutomatonDebug.Log($"[GROUPCHAT] RemoteConversationService.RunGroupTurnAsync: allowing read-only '{permission.Permission}' for {request.MemberName}");
                return Task.CompletedTask;
            },
            AskQuestionCallback = _ =>
            {
                AutomatonDebug.LogWarning($"[GROUPCHAT] RemoteConversationService.RunGroupTurnAsync: refusing a question on {request.MemberName}'s chat turn");
                throw new InvalidOperationException("Questions cannot be asked from the group chat. Ask in your reply instead.");
            },
            GroupTurn = request.Turn,
            UIMessageCallback = _ => { }
        };

        var hooks = new ConversationTurnProcessorHooks
        {
            // A chat turn reads a little and answers; a long tool run belongs in an assignment.
            MaxToolRoundTripsPerUserMessage = 12,
            MaxRoundTripBudgetRefills = 0,
            MaxOutputTokens = maxOutput,
            EnforceToolUseGrounding = false,
            OnTextDelta = onTextDelta,
            OnToolCallStarting = toolCall =>
                onStreamEvent?.Invoke(new RemoteConversationStreamEvent
                {
                    Kind = "tool_call_started",
                    ToolName = toolCall.Tool,
                    ToolArguments = ConversationMessageFactory.DeserializeToolArgumentsSafely(toolCall.Arguments)
                }),
            OnToolCallCompleted = (toolCall, result) =>
                onStreamEvent?.Invoke(new RemoteConversationStreamEvent { Kind = "tool_call_completed", ToolName = toolCall.Tool, ToolResult = result }),
            OnToolCallFailed = (toolCall, ex) =>
                onStreamEvent?.Invoke(new RemoteConversationStreamEvent { Kind = "tool_call_failed", ToolName = toolCall.Tool, ErrorMessage = ex.Message }),
            OnTurnIncomplete = reason =>
                onStreamEvent?.Invoke(new RemoteConversationStreamEvent { Kind = "turn_incomplete", ErrorMessage = reason }),
            OnProviderRetrying = (attempt, delay, error) =>
                onStreamEvent?.Invoke(new RemoteConversationStreamEvent
                {
                    Kind = "provider_retrying",
                    ErrorMessage = $"Lost the connection to the model ({error.Message.TrimEnd('.')}). Retrying in {delay.TotalSeconds:0}s, attempt {attempt}."
                }),
            GenerateResponseAsync = async (requestMessages, toolSchemas, textDelta, token) =>
            {
                var streamed = new StringBuilder();
                Action<string>? forward = textDelta == null ? null : delta =>
                {
                    streamed.Append(delta);
                    textDelta(delta);
                };

                var response = await provider.GenerateResponseAsync(
                    requestMessages,
                    toolSchemas,
                    resolution.ModelId,
                    temperature: _llmConfig.Temperature,
                    maxTokens: maxOutput,
                    cancellationToken: token,
                    textDeltaCallback: forward).ConfigureAwait(false);

                if (response != null && string.IsNullOrEmpty(response.Text) && streamed.Length > 0)
                {
                    response.Text = streamed.ToString();
                }

                AutomatonDebug.Log($"[GROUPCHAT] RemoteConversationService.RunGroupTurnAsync: {request.MemberName} answered - textLength={response?.Text?.Length ?? 0}, toolCalls={response?.ToolCalls?.Count ?? 0}, finish='{response?.FinishReason}'");
                return response;
            }
        };

        await _conversationTurnProcessor.ProcessAsync(toolContext, hooks, cancellationToken).ConfigureAwait(false);

        if (request.Turn.Passed)
        {
            AutomatonDebug.Log($"[GROUPCHAT] RemoteConversationService.RunGroupTurnAsync: Exit - {request.MemberName} passed (tool)");
            return Automaton.Core.Services.GroupChat.GroupTurnResult.Pass();
        }

        var reply = messages
            .Skip(firstNew)
            .Where(message => string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            .Select(message => ConversationSearchService.StripReasoning(message.Content) ?? string.Empty)
            .LastOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? string.Empty;

        if (request.Turn.MayPass && Automaton.Core.Services.GroupChat.GroupChatToolPolicy.IsPassText(reply))
        {
            AutomatonDebug.Log($"[GROUPCHAT] RemoteConversationService.RunGroupTurnAsync: Exit - {request.MemberName} passed (text '{reply.Trim()}')");
            return Automaton.Core.Services.GroupChat.GroupTurnResult.Pass();
        }

        AutomatonDebug.Log($"[GROUPCHAT] RemoteConversationService.RunGroupTurnAsync: Exit - {request.MemberName} replied, {reply.Length} char(s)");
        return Automaton.Core.Services.GroupChat.GroupTurnResult.Reply(reply.Trim());
    }

    /// <summary>
    /// "Run roles now": the named roles (every enabled one when the list is empty) review the
    /// conversation as it stands - its last turn, its goal, its git state - and the assistant
    /// acts on what they say, round after round as after a turn. No user message is added and
    /// the model is not asked anything first. The roles run whatever their invocation setting
    /// and whether or not the chat has "Use Roles" on: asking is the whole point.
    /// </summary>
    public Task<RemoteConversationTranscript> RunRolesNowAsync(
        string stateId,
        string displayName,
        string fallbackWorkingDirectory,
        IReadOnlyList<string> roleKeys,
        Action<string>? onTextDelta = null,
        Action<RemoteConversationStreamEvent>? onStreamEvent = null,
        Func<PermissionRequest, Task>? askPermission = null,
        Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null,
        CancellationToken cancellationToken = default)
    {
        if (roleKeys == null)
        {
            throw new ArgumentNullException(nameof(roleKeys));
        }

        return RunConversationAsync(stateId, displayName, fallbackWorkingDirectory, string.Empty, onTextDelta, onStreamEvent,
            askPermission, askQuestion, calendarTaskId: null, rawStreamRecorder: null, attachments: null, rolesNow: roleKeys, interactions: null, guest: null, cancellationToken);
    }

    private async Task<RemoteConversationTranscript> RunConversationAsync(
        string stateId,
        string displayName,
        string fallbackWorkingDirectory,
        string userMessage,
        Action<string>? onTextDelta,
        Action<RemoteConversationStreamEvent>? onStreamEvent,
        Func<PermissionRequest, Task>? askPermission,
        Func<QuestionRequest, Task<QuestionResponse>>? askQuestion,
        string? calendarTaskId,
        RawStreamRecorder? rawStreamRecorder,
        IReadOnlyList<ChatAttachment>? attachments,
        IReadOnlyList<string>? rolesNow,
        RemoteConversationInteractions? interactions,
        GuestTurn? guest,
        CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"RemoteConversationService.SendMessageWithStreamingAsync: Entry - stateId={stateId}, messageLength={userMessage?.Length ?? 0}, attachments={attachments?.Count ?? 0}, streaming={onTextDelta != null}, rolesNow={(rolesNow == null ? "no" : rolesNow.Count == 0 ? "all" : string.Join(",", rolesNow))}");
        if (string.IsNullOrWhiteSpace(stateId))
        {
            throw new InvalidOperationException("Conversation state id is required.");
        }

        // An attachment on its own is a legitimate turn - "look at this" with a pasted
        // screenshot and no typed text is the common case for image input. A roles-only run
        // has no message by design.
        if (rolesNow == null && string.IsNullOrWhiteSpace(userMessage) && (attachments == null || attachments.Count == 0))
        {
            throw new InvalidOperationException("Message is empty.");
        }

        using var turnLease = await ConversationExecutionGate.EnterAsync(stateId, cancellationToken).ConfigureAwait(false);
        var persistence = new ConversationPersistenceService(stateId);
        var state = await persistence.LoadStateAsync().ConfigureAwait(false);
        if (state == null)
        {
            state = new ConversationState
            {
                Directory = fallbackWorkingDirectory,
                Worktree = fallbackWorkingDirectory
            };
        }
        else
        {
            state.Directory = string.IsNullOrWhiteSpace(state.Directory) ? fallbackWorkingDirectory : state.Directory;
            state.Worktree = string.IsNullOrWhiteSpace(state.Worktree) ? state.Directory : state.Worktree;
        }
        state.Messages ??= [];
        persistence = new ConversationPersistenceService(stateId, state.ProjectId);
        NormalizeConversationMessages(state.Messages);

        var modelSelection = ResolveModelSelection(state);
        state.CompressionSettings = modelSelection.CompressionSettings;

        // Staged attachments are written to disk here rather than on the sending device:
        // the path handed to the model has to exist on the machine whose file tools will
        // open it, and for a remote chat that is this one.
        if (rolesNow == null)
        {
            var messageText = AttachmentMaterializer.Materialize(
                attachments,
                (userMessage ?? string.Empty).Trim(),
                state.Directory ?? fallbackWorkingDirectory ?? string.Empty);

            // Saved with the guest's tag, so the model, the owner's transcript and every
            // later turn can tell who said it. The tag goes on first: whatever the guest
            // typed, including a tag of their own, comes after their real one.
            if (guest != null)
            {
                messageText = GuestMessageFormat.Wrap(guest.GuestName, messageText);
                AutomatonDebug.Log($"RemoteConversationService.SendMessageWithStreamingAsync: tagged message as guest '{guest.GuestName}' (invite {guest.InviteId})");
            }

            state.Messages.Add(new Message
            {
                Id = Guid.NewGuid().ToString(),
                Role = "user",
                Content = messageText,
                Attachments = attachments?.ToList() ?? []
            });
        }
        else
        {
            // The roles review the last turn, so it is the one they are told the user asked for.
            userMessage = state.Messages.LastOrDefault(message =>
                string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content ?? string.Empty;
            AutomatonDebug.Log($"RemoteConversationService.RunRolesNowAsync: reviewing the turn that answered a {userMessage.Length}-char user message; {state.Messages.Count} message(s) in the chat");
        }

        // Capture the registered callbacks at this point in time.
        // They may be null (no UI registered) or set to interactive handlers.
        var effectiveAskPermission = askPermission ?? this.AskPermissionCallback;

        // Per-call override, same shape as askPermission above. The Director's workers
        // need their questions routed to the Director rather than to a chat dialog the
        // human is not looking at, and the service-level callback is shared by every
        // conversation so it cannot tell them apart.
        var effectiveAskQuestion = askQuestion ?? this.AskQuestionCallback;
        var uiMessage = this.UIMessageCallback;

        var toolContext = new ToolContext
        {
            SessionId = string.IsNullOrWhiteSpace(state.SessionId) ? Guid.NewGuid().ToString() : state.SessionId,
            MessageId = Guid.NewGuid().ToString(),
            Agent = string.IsNullOrWhiteSpace(state.Agent) ? "remote-chat" : state.Agent,
            Directory = state.Directory,
            Worktree = state.Worktree,
            ProjectId = state.ProjectId,
            CalendarTaskId = calendarTaskId,
            ResponseVerbosity = state.Verbosity,
            ConversationStateId = stateId,
            IsCloudModel = modelSelection.Resolution.ProviderConfig?.IsCloud == true,
            CancellationToken = cancellationToken,
            Messages = state.Messages ?? [],
            AskPermissionCallback = async request =>
            {
                // A guest's turn has no tools, so nothing should ever ask. If something does,
                // the answer is no - ahead of FULL mode and the global override, which are the
                // owner's settings for the owner's turns.
                if (guest != null)
                {
                    AutomatonDebug.LogWarning($"[RemoteConversationService] Denying '{request.Permission}' on guest '{guest.GuestName}'s turn");
                    throw new UnauthorizedAccessException("Nothing needing permission can run while a guest is talking.");
                }

                // The global override from Settings comes first, read live so a change applies
                // to the very next request. "all" also covers unattended runs, whose ask
                // callback would otherwise stop the run for a human who is not there.
                var permissionOverride = PermissionOverride.Normalize(CurrentConfig.PermissionOverride);
                if (PermissionOverride.AllowsWithoutAsking(permissionOverride, state.FullPermissionMode))
                {
                    AutomatonDebug.Log($"[RemoteConversationService] Auto-allowing permission ({(permissionOverride == PermissionOverride.All ? "global override: all" : "FULL mode")}): {request.Permission}");
                    return;
                }

                if (permissionOverride == PermissionOverride.Ask && state.FullPermissionMode)
                {
                    AutomatonDebug.Log($"[RemoteConversationService] Chat is FULL but the global override is 'ask' - asking: {request.Permission}");
                }

                // ASK mode: delegate to registered callback if available
                if (effectiveAskPermission != null)
                {
                    AutomatonDebug.Log($"[RemoteConversationService] Delegating permission request to interactive handler: {request.Permission}");
                    await effectiveAskPermission(request).ConfigureAwait(false);
                    return;
                }

                // Fallback: deny with a clear message (remote clients without UI)
                AutomatonDebug.LogWarning($"[RemoteConversationService] Denying permission in ASK mode (no interactive handler): {request.Permission}. Switch to FULL mode to allow tools.");
                throw new UnauthorizedAccessException(
                    $"Permission denied for '{request.Permission}'. The conversation is in ASK mode. " +
                    "Click the 'Perm: ASK' button in Chat Controls to switch to FULL mode and allow tool execution.");
            },
            // A guest's question would surface as a prompt to the owner, who did not ask it.
            AskQuestionCallback = guest == null ? effectiveAskQuestion : _ =>
            {
                AutomatonDebug.LogWarning($"[RemoteConversationService] Refusing a question on guest '{guest.GuestName}'s turn");
                throw new InvalidOperationException("Questions cannot be asked while a guest is talking.");
            },
            Guest = guest,
            AskPermissionWithCancellationCallback = interactions == null ? null : async (request, token) =>
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, token);
                lifetime.Token.ThrowIfCancellationRequested();
                var permissionOverride = PermissionOverride.Normalize(CurrentConfig.PermissionOverride);
                if (PermissionOverride.AllowsWithoutAsking(permissionOverride, state.FullPermissionMode)) return;
                await interactions.Permission(request, lifetime.Token).ConfigureAwait(false);
            },
            AskQuestionWithCancellationCallback = interactions == null ? null : async (request, token) =>
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, token);
                lifetime.Token.ThrowIfCancellationRequested();
                return await interactions.Question(request, lifetime.Token).ConfigureAwait(false);
            },
            UIMessageCallback = uiMessage == null ? _ => { } : message => uiMessage(stateId, message)
        };

        // Save user message BEFORE processing so it's preserved even if processing fails
        var saveSuccess = await persistence.SaveStateAsync(state).ConfigureAwait(false);
        if (!saveSuccess)
        {
            AutomatonDebug.LogError($"RemoteConversationService.SendMessageWithStreamingAsync: Failed to persist user message for {stateId}");
        }

        // A host capability is offered only after its parent has a durable turn.
        // Not for a guest: a hosted capability is a tool, and a guest's turn has none.
        using var hostBinding = saveSuccess && guest == null ? _bindTurn?.Invoke(toolContext, new HostedConversationTurnBinding(
            modelSelection.ProviderKey, modelSelection.ModelId, modelSelection.Resolution.ProviderConfig,
            state.ReasoningEffort, state.FullPermissionMode, state.DisplayName ?? displayName,
            modelSelection.CompressionSettings, modelSelection.Configuration, modelSelection.Runtime)) : null;

        // Streaming state must be hoisted to method scope so the catch block can clean up orphaned placeholders
        ConversationPersistenceService.StreamingMessageState? streamingState = null;
        string? streamingMessageId = null;

        // The text streamed by the model call currently in flight. Reset per call, so a Stop
        // keeps only what has not already been committed as a message by an earlier step.
        StringBuilder? currentCallStreamedText = null;

        Exception? processingException = null;

        // Built only if the turn ever needs it; see SuppressThinking.
        AI.Interfaces.IAIProvider? thinkingFreeProvider = null;

        // Hoisted out of the ProcessAsync call so the post-role continuation turn
        // further down can reuse exactly the same streaming and permission plumbing
        // as the main turn instead of duplicating it.
        // Declared before it is built so the generate hook below can read the flags the
        // processor sets on it during the turn.
        var lastMidTurnCompactionRoundTrip = -MinRoundTripsBetweenMidTurnCompactions;
        ConversationTurnProcessorHooks turnHooks = null!;
        turnHooks = new ConversationTurnProcessorHooks
                {
                    MaxToolRoundTripsPerUserMessage = _maxToolRoundTripsPerUserMessage,
                    MaxRoundTripBudgetRefills = _maxRoundTripBudgetRefills,
                    MaxOutputTokens = modelSelection.MaxOutputTokens ?? (_bindTurn == null ? null : modelSelection.Runtime.MaxTokens),
                    EnforceToolUseGrounding = _enforceToolUseGrounding,
                    FilterToolSchemas = _filterToolSchemas,
                    BeforeRoundTripAsync = async (roundTripContext, roundTrip, token) =>
                    {
                        streamingState = null;
                        streamingMessageId = null;

                        // A send is compacted before its first request, and that used to be the
                        // only time. One long turn then grew far past the limit it was started
                        // under - on 3 Oct 2026 from 13 messages to a 121,209 token prompt the
                        // server refused - so the limit is checked before every later request too.
                        //
                        // Not on consecutive requests: when what is left after compacting is
                        // still over the trigger (one enormous tool result), compacting again
                        // straight away frees nothing and summarises the model's own last
                        // steps out from under it. The provider's refusal is the backstop then.
                        if (roundTrip > 0 && roundTrip - lastMidTurnCompactionRoundTrip >= MinRoundTripsBetweenMidTurnCompactions)
                        {
                            var compacted = await CompressConversationIfNeededAsync(
                                roundTripContext,
                                modelSelection,
                                onStreamEvent,
                                token).ConfigureAwait(false);
                            if (compacted)
                            {
                                lastMidTurnCompactionRoundTrip = roundTrip;
                                AutomatonDebug.LogWarning($"RemoteConversationService.BeforeRoundTripAsync: compacted mid-turn before round trip {roundTrip} (stateId={stateId}, messageCount={roundTripContext.Messages.Count})");
                            }
                        }

                        RaiseLiveContextUsage(stateId, roundTripContext, modelSelection.CompressionSettings, roundTrip);
                    },
                    CreateAssistantMessageId = () => streamingMessageId ?? Guid.NewGuid().ToString(),
                    OnTextDelta = onTextDelta,
                    OnToolCallStarting = toolCall =>
                        onStreamEvent?.Invoke(new RemoteConversationStreamEvent
                        {
                            Kind = "tool_call_started",
                            ToolName = toolCall.Tool,
                            ToolArguments = ConversationMessageFactory.DeserializeToolArgumentsSafely(toolCall.Arguments)
                        }),
                    OnToolCallCompleted = (toolCall, result) =>
                        onStreamEvent?.Invoke(new RemoteConversationStreamEvent
                        {
                            Kind = "tool_call_completed",
                            ToolName = toolCall.Tool,
                            ToolResult = result
                        }),
                    OnToolCallFailed = (toolCall, ex) =>
                        onStreamEvent?.Invoke(new RemoteConversationStreamEvent
                        {
                            Kind = "tool_call_failed",
                            ToolName = toolCall.Tool,
                            ErrorMessage = ex.Message
                        }),
                    OnTurnIncomplete = reason =>
                        onStreamEvent?.Invoke(new RemoteConversationStreamEvent
                        {
                            Kind = "turn_incomplete",
                            ErrorMessage = reason
                        }),

                    OnContextOverflow = (promptTokens, contextSize) =>
                        onStreamEvent?.Invoke(new RemoteConversationStreamEvent
                        {
                            Kind = "context_overflow",
                            ErrorMessage = $"The request was {promptTokens} tokens but the model's context window is {contextSize}. Compacting the conversation and resending."
                        }),

                    // Forced, because the provider has already proved the payload
                    // is too big — the local estimate that gates normal compaction
                    // is exactly what was wrong.
                    ForceCompactAsync = async (toolContext, token) =>
                        await CompressConversationIfNeededAsync(
                            toolContext,
                            modelSelection,
                            onStreamEvent,
                            token,
                            force: true).ConfigureAwait(false),

                    OnToolProgress = (toolCall, text) =>
                        onStreamEvent?.Invoke(new RemoteConversationStreamEvent
                        {
                            Kind = "tool_progress",
                            ToolName = toolCall.Tool,
                            ErrorMessage = text
                        }),

                    OnProviderRetrying = (attempt, delay, error) =>
                        onStreamEvent?.Invoke(new RemoteConversationStreamEvent
                        {
                            Kind = "provider_retrying",
                            ErrorMessage = $"Lost the connection to the model ({error.Message.TrimEnd('.')}). Retrying in {delay.TotalSeconds:0}s, attempt {attempt} - press Stop to give up."
                        }),

                    OnStreamingLoopAborted = (_, diagnosis) =>
                        // The partial message is kept and already finalized, so
                        // unlike a rejection there is no placeholder to clean up.
                        onStreamEvent?.Invoke(new RemoteConversationStreamEvent
                        {
                            Kind = "streaming_loop_aborted",
                            ErrorMessage = $"The model was repeating itself and was stopped mid-response ({diagnosis}). Retrying with a different approach."
                        }),
                    OnAssistantResponseRejected = (_, reason) =>
                    {
                        if (streamingState != null && streamingMessageId != null && persistence != null)
                        {
                            persistence.CleanupStreamingPlaceholder(streamingMessageId);
                        }

                        streamingState = null;
                        streamingMessageId = null;

                        onStreamEvent?.Invoke(new RemoteConversationStreamEvent
                        {
                            Kind = "assistant_response_rejected",
                            ErrorMessage = reason
                        });
                    },
                    GenerateResponseAsync = async (messages, toolSchemas, textDelta, token) =>
                    {
                        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] RemoteConversationService GenerateResponseAsync: Entry - {messages?.Count ?? 0} messages, toolSchemas={toolSchemas?.Count ?? 0}");
                        var streamedText = new StringBuilder();

                        // A cancelled turn is handled outside this lambda, and only the text of
                        // the call that was interrupted is uncommitted - earlier calls in the
                        // same turn already became messages when their tool calls ran.
                        currentCallStreamedText = streamedText;

                        Action<string>? forwardingTextDelta = null;
                        if (textDelta != null)
                        {
                            forwardingTextDelta = delta =>
                            {
                                if (!string.IsNullOrEmpty(delta))
                                {
                                    streamedText.Append(delta);

                                    // Create streaming placeholder on first chunk
                                    if (streamingMessageId == null && persistence != null)
                                    {
                                        streamingMessageId = Guid.NewGuid().ToString();
                                        streamingState = persistence.BeginStreamingAsync(streamingMessageId, "assistant", userMessage.Trim());
                                        if (streamingState == null)
                                        {
                                            AutomatonDebug.LogError($"RemoteConversationService: Failed to create streaming placeholder");
                                        }
                                    }

                                    if (streamingState != null && persistence != null)
                                    {
                                        persistence.AppendStreamingChunk(streamingState, delta, saveEveryNChunks: 1);
                                    }

                                    textDelta(delta);
                                }
                            };
                        }

                        // The processor raises SuppressThinking once a model has looped inside
                        // its reasoning channel until the nudges ran out. Take the channel
                        // away for the rest of the turn by asking the same model again with
                        // thinking off, built once and reused.
                        var provider = turnHooks.SuppressThinking
                            ? thinkingFreeProvider ??= _providerFactory.CreateProvider(
                                modelSelection.ProviderKey,
                                ReasoningEffortSettings.ApplyTo(modelSelection.EffectiveConfig, ReasoningEffortSettings.None))
                            : modelSelection.Provider;

                        var response = await provider.GenerateResponseAsync(
                            messages,
                            toolSchemas,
                            modelSelection.ModelId,
                            temperature: modelSelection.Runtime.Temperature,
                            maxTokens: modelSelection.MaxOutputTokens ?? modelSelection.Runtime.MaxTokens,
                            cancellationToken: token,
                            textDeltaCallback: forwardingTextDelta,
                            rawStreamRecorder: rawStreamRecorder).ConfigureAwait(false);

                        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] RemoteConversationService GenerateResponseAsync: got response - textLen={response?.Text?.Length ?? 0}, toolCalls={response?.ToolCalls?.Count ?? 0}");

                        if (response != null &&
                            string.IsNullOrEmpty(response.Text) &&
                            streamedText.Length > 0)
                        {
                            response.Text = streamedText.ToString();
                            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] RemoteConversationService GenerateResponseAsync: used streamedText fallback, len={streamedText.Length}");
                        }

                        // Finalize streaming message with accumulated text
                        if (streamingState != null && streamingMessageId != null)
                        {
                            var finalContent = streamedText.ToString();
                            persistence.FinalizeStreamingMessage(streamingState, finalContent, messageIndex: messages.Count);
                            AutomatonDebug.Log($"RemoteConversationService: Finalized streaming message {streamingMessageId} with {finalContent.Length} chars");
                        }

                        return response;
                    }
                };

        try
        {
            // Compress conversation if needed before processing
            await CompressConversationIfNeededAsync(toolContext, modelSelection, onStreamEvent, cancellationToken).ConfigureAwait(false);

            // A roles-only run asks the model nothing first: the roles speak, then it answers them.
            if (rolesNow == null)
            {
                await _conversationTurnProcessor.ProcessAsync(
                    toolContext,
                    turnHooks,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Stopping is not the same as failing. When the user pressed Stop, whatever the
            // model had already said is kept: it goes into the conversation as a normal
            // assistant message, so it survives navigation, reloads and the next request's
            // context. Every other failure still discards the half-written row, because there
            // the partial text is a symptom rather than something the user asked to keep.
            var stoppedByUser = ex is OperationCanceledException;
            var partialText = currentCallStreamedText?.ToString() ?? string.Empty;

            if (streamingState != null && streamingMessageId != null && persistence != null)
            {
                try
                {
                    if (stoppedByUser && !string.IsNullOrWhiteSpace(partialText))
                    {
                        AutomatonDebug.Log($"RemoteConversationService.SendMessageWithStreamingAsync: user stopped generation, keeping {partialText.Length} partial chars as messageId={streamingMessageId}");

                        // The placeholder row is dropped and the text re-added as a real
                        // message instead of being finalised in place: the save below rewrites
                        // the message rows from this list anyway, and a row left at
                        // MessageIndex -1 would load ahead of the system prompt.
                        persistence.CleanupStreamingPlaceholder(streamingMessageId);
                        toolContext.Messages.Add(new Message
                        {
                            Id = streamingMessageId,
                            Role = "assistant",
                            Content = partialText
                        });
                    }
                    else
                    {
                        persistence.CleanupStreamingPlaceholder(streamingMessageId);
                    }
                }
                catch (Exception exx)
                {
                    AutomatonDebug.LogError("Exception in SendMessageWithStreamingAsync(): " + exx.Message + exx.InnerException + exx.StackTrace);
                }
            }

            // Processing failed - user message was already saved above
            // Re-throw so the caller knows processing failed, but the user message is safe
            processingException = ex;
            AutomatonDebug.LogError($"RemoteConversationService.SendMessageWithStreamingAsync: Processing failed but user message was preserved: {ex.Message}");
        }

        // Roles run here, in the host, because this is the only place a completed turn
        // is observed for a normal chat — the UI hands every send to the conversation
        // host and never runs the turn itself.
        // Roles review work and can send the model off to do more of it, with tools; a
        // guest's turn does no work, so they have nothing to review.
        if (processingException == null && guest != null)
        {
            AutomatonDebug.Log($"[Roles] SendMessageWithStreamingAsync: skipping roles for {stateId} - guest '{guest.GuestName}'s turn");
        }
        else if (processingException == null)
        {
            await RunConfiguredRolesAsync(
                state,
                toolContext,
                modelSelection,
                turnHooks,
                userMessage,
                onStreamEvent,
                cancellationToken,
                rolesNow).ConfigureAwait(false);
        }
        else
        {
            AutomatonDebug.Log($"[Roles] SendMessageWithStreamingAsync: skipping roles for {stateId} because the turn failed");
        }

        state.SessionId = toolContext.SessionId;
        state.MessageId = toolContext.MessageId;
        state.Agent = toolContext.Agent;
        state.Directory = toolContext.Directory;
        state.Worktree = toolContext.Worktree;
        state.Messages = toolContext.Messages;

        if (state.Messages == null)
        {
            throw new InvalidOperationException("Messages list is null.");
        }
        
        // Settings changed while this turn ran were held rather than written, because this save
        // would have overwritten them. They go into it instead.
        var heldSettings = ConversationSettingsDuringTurn.Take(stateId);
        if (heldSettings != null)
        {
            AutomatonDebug.Log($"RemoteConversationService.SendMessageWithStreamingAsync: saving settings changed during the turn for {stateId}: {heldSettings}");
            heldSettings.ApplyTo(state);
        }

        // Save the full state (with AI response or error) after processing
        saveSuccess = persistence != null && await persistence.SaveStateAsync(state).ConfigureAwait(false);
        if (!saveSuccess)
        {
            AutomatonDebug.LogError($"RemoteConversationService.SendMessageWithStreamingAsync: Failed to persist final conversation state for {stateId} with {state.Messages.Count} messages");
            if (heldSettings != null)
            {
                // The writer started when they were first held is still waiting for this turn's
                // gate, so it writes them as soon as the turn lets go. Were none waiting, they
                // stay held for the next turn's save, and the transcript keeps showing them.
                var noWriterWaiting = ConversationSettingsDuringTurn.Restore(stateId, heldSettings, callerStartsWriter: false);
                AutomatonDebug.LogWarning($"RemoteConversationService.SendMessageWithStreamingAsync: settings held for {stateId} were put back after the failed save (noWriterWaiting={noWriterWaiting})");
            }
        }

        AutomatonDebug.Log($"RemoteConversationService.SendMessageWithStreamingAsync: Exiting - messageCount={state.Messages?.Count ?? 0}, saveSuccess={saveSuccess}, processingFailed={processingException != null}");

        if (processingException != null)
        {
            throw processingException;
        }
        return new RemoteConversationTranscript
        {
            DisplayName = displayName,
            Revision = state.Revision,
            StateId = stateId,
            SessionId = state.SessionId,
            Directory = state.Directory,
            Worktree = state.Worktree,
            LastSavedAt = state.LastSavedAt.ToString("O"),
            UseRolesEnabled = state.UseRolesEnabled,
            ShowThinkingEnabled = state.ShowThinkingEnabled,
            ShowToolCallsEnabled = state.ShowToolCallsEnabled,
            CollapseThinkingEnabled = state.CollapseThinkingEnabled,
            CollapseToolCallsEnabled = state.CollapseToolCallsEnabled,
            SelectedProviderKey = state.SelectedProviderKey,
            SelectedModelId = state.SelectedModelId,
            ResolvedProviderKey = modelSelection.Resolution.ProviderKey,
            ResolvedModelId = modelSelection.Resolution.ModelId,
            ResolvedBaseUrl = modelSelection.Resolution.BaseUrl,
            ModelSubstitutionReason = modelSelection.Resolution.SubstitutionReason,
            ReasoningEffort = state.ReasoningEffort,
            Verbosity = state.Verbosity,
            TaskList = Automaton.Core.Services.TaskLists.ChatTaskListStore.ReadSafely(state.SessionId),
            IsProcessing = state.IsProcessing,
            StatusText = state.StatusText,
            ContextUsage = RemoteConversationTranscript.BuildContextUsage(state.Messages ?? [], modelSelection.CompressionSettings),
            AvailableModels = BuildRemoteModelOptions(),
            TotalMessageCount = state.Messages?.Count ?? 0,
            Messages = (state.Messages ?? [])
                .Where(message => message != null)
                .Select(message => new RemoteConversationTranscriptMessage
                {
                    Id = message.Id ?? string.Empty,
                    Role = message.Role ?? string.Empty,
                    Content = message.Content ?? string.Empty,
                    Parts = message.Parts ?? [],
                    // Metadata only; the bytes stay in the attachment store.
                    Attachments = RemoteConversationTranscriptMessage.Describe(message.Attachments)
                })
                .ToList()
        };
    }

    /// <summary>
    /// Runs the configured roles against the turn that just finished, appends their
    /// replies to the conversation, and then lets the main model act on that feedback.
    ///
    /// Role replies are written straight into <paramref name="toolContext"/>.Messages so
    /// the caller persists them with the rest of the turn and returns them in the
    /// transcript — that is what makes them survive a reload and reach other devices.
    /// </summary>
    private async Task RunConfiguredRolesAsync(
        ConversationState state,
        ToolContext toolContext,
        ResolvedConversationModelSelection modelSelection,
        ConversationTurnProcessorHooks turnHooks,
        string userMessage,
        Action<RemoteConversationStreamEvent>? onStreamEvent,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? rolesNow = null)
    {
        AutomatonDebug.Log($"[Roles] Enter {nameof(RunConfiguredRolesAsync)} - stateNull={state == null}, toolContextNull={toolContext == null}, useRoles={state?.UseRolesEnabled}, rolesNow={(rolesNow == null ? "no" : rolesNow.Count == 0 ? "all" : string.Join(",", rolesNow))}");

        if (state == null || toolContext == null || modelSelection == null || turnHooks == null)
        {
            AutomatonDebug.LogWarning($"[Roles] Exit {nameof(RunConfiguredRolesAsync)} - required argument was null");
            return;
        }

        // Asked for by name, roles run even in a chat that does not run them after its turns.
        if (!state.UseRolesEnabled && rolesNow == null)
        {
            AutomatonDebug.Log($"[Roles] Exit {nameof(RunConfiguredRolesAsync)} - roles are disabled for this conversation");
            return;
        }

        if (toolContext.Messages == null)
        {
            AutomatonDebug.LogWarning($"[Roles] Exit {nameof(RunConfiguredRolesAsync)} - conversation has no message list");
            return;
        }

        // Read the current config at the point roles run so a newly enabled or edited
        // after_each_turn role takes effect immediately, without restarting Automaton.
        var currentConfig = CurrentConfig;

        // A role is a short critique, not a task: ask for it without thinking where the model
        // and endpoint allow that (as the reply suggestion does), so the whole budget goes on the
        // answer. Where they do not, RunRolesAsync gives the role room to think first.
        var thinkingOff = ReplySuggestions.CanTurnThinkingOff(modelSelection.Resolution.ProviderConfig, state.ReasoningEffort);
        var roleProvider = thinkingOff
            ? _providerFactory.CreateProvider(
                modelSelection.ProviderKey,
                ReasoningEffortSettings.ApplyTo(modelSelection.Resolution.ProviderConfig, ReasoningEffortSettings.None))
            : modelSelection.Provider;
        AutomatonDebug.Log($"[Roles] {nameof(RunConfiguredRolesAsync)}: {modelSelection.ProviderKey}:{modelSelection.ModelId}, thinking {(thinkingOff ? "off for the roles" : "left as the chat has it")}");

        // Roles look at the work where it lives: the goal's folder when the chat is on a goal,
        // since a chat's own directory (often the home folder) is not a repository and a Code
        // Critic there had no changes to read.
        var roleDirectory = ResolveRoleDirectory(toolContext);

        // A role may name its own provider - a cloud critic over a chat that runs locally.
        var resolveRoleModel = RoleExecutionService.CreateRoleModelResolver(currentConfig, _providerFactory, _llmConfig?.MaxTokens);

        // Round after round until every role passes: a "keep going" role can then carry the chat
        // through a plan instead of stopping at the first "Next: ..." (RoleExecutionService.RunRoundsAsync).
        var rounds = await RoleExecutionService.RunRoundsAsync(
            round => RoleExecutionService.RunRolesAsync(
                currentConfig,
                roleProvider,
                modelSelection.ModelId,
                modelSelection.Runtime?.MaxTokens,
                toolContext.Messages,
                roleDirectory,
                toolContext.ProjectPath,
                userMessage,
                isAutomationTurn: false,
                onRoleFailed: (roleKey, error) => onStreamEvent?.Invoke(new RemoteConversationStreamEvent
                {
                    Kind = "role_failed",
                    ErrorMessage = $"Role '{roleKey}' failed: {error}"
                }),
                cancellationToken,
                thinkingOff,
                resolveRoleModel,
                RoleExecutionService.LoadWorkContext(toolContext.ProjectId, toolContext.SessionId),
                rolesNow),
            (roleResponses, round) => ActOnRoleFeedbackAsync(roleResponses, round, toolContext, turnHooks, onStreamEvent, cancellationToken),
            reason => onStreamEvent?.Invoke(new RemoteConversationStreamEvent
            {
                Kind = "role_failed",
                ErrorMessage = reason
            }),
            cancellationToken).ConfigureAwait(false);

        AutomatonDebug.Log($"[Roles] Exit {nameof(RunConfiguredRolesAsync)} - {rounds} round(s) of role feedback, messageCount={toolContext.Messages.Count}");
    }

    /// <summary>The folder roles review: the chat's goal folder when there is one, else the chat's directory.</summary>
    private static string? ResolveRoleDirectory(ToolContext toolContext)
    {
        try
        {
            var goalFolder = Automaton.Core.Services.Goals.GoalChatFolder.Resolve(
                new Automaton.Core.Services.Goals.GoalTrackingService(),
                toolContext.ProjectId,
                toolContext.SessionId);
            AutomatonDebug.Log($"[Roles] {nameof(ResolveRoleDirectory)}: {(goalFolder != null ? $"goal folder {goalFolder}" : $"chat directory {toolContext.Directory}")}");
            return goalFolder ?? toolContext.Directory;
        }
        catch (Exception ex)
        {
            // Roles still run on the chat's own directory; a goal lookup must not stop them.
            AutomatonDebug.LogWarning($"[Roles] {nameof(ResolveRoleDirectory)}: goal folder lookup failed, using the chat directory - {ex.GetType().Name}: {ex.Message}");
            return toolContext.Directory;
        }
    }

    /// <summary>
    /// Writes one round's role replies into the conversation and runs the assistant's turn on
    /// them. Returns false when that turn did not run, which ends the rounds.
    /// </summary>
    private async Task<bool> ActOnRoleFeedbackAsync(
        List<RoleResponse> roleResponses,
        int round,
        ToolContext toolContext,
        ConversationTurnProcessorHooks turnHooks,
        Action<RemoteConversationStreamEvent>? onStreamEvent,
        CancellationToken cancellationToken)
    {
        foreach (var roleResponse in roleResponses)
        {
            var content = RoleExecutionService.FormatRoleContent(roleResponse.RoleName, roleResponse.Text);
            toolContext.Messages.Add(new Message
            {
                Id = Guid.NewGuid().ToString(),
                Role = "assistant",
                Content = content
            });

            AutomatonDebug.Log($"[Roles] {nameof(ActOnRoleFeedbackAsync)}: round {round} - appended reply from role '{roleResponse.RoleKey}' ({content.Length} chars)");
            onStreamEvent?.Invoke(new RemoteConversationStreamEvent
            {
                Kind = "role_response",
                RoleName = roleResponse.RoleName,
                RoleText = roleResponse.Text
            });
        }

        // Let the main model act on the feedback. The turn itself does not run roles - the
        // rounds loop runs them again afterwards, until they have nothing left to say.
        toolContext.Messages.Add(new Message
        {
            Id = Guid.NewGuid().ToString(),
            Role = "user",
            Content = RoleExecutionService.ContinuationPrompt
        });

        try
        {
            AutomatonDebug.Log($"[Roles] {nameof(ActOnRoleFeedbackAsync)}: round {round} - running the assistant's turn on {roleResponses.Count} role response(s)");
            await _conversationTurnProcessor.ProcessAsync(
                toolContext,
                turnHooks,
                cancellationToken).ConfigureAwait(false);
            return !cancellationToken.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.LogWarning($"[Roles] {nameof(ActOnRoleFeedbackAsync)}: round {round} - the turn was stopped");
            return false;
        }
        catch (Exception ex)
        {
            // The role replies are already in the conversation and worth keeping, so a
            // failed continuation must not take the whole turn down with it.
            AutomatonDebug.LogError($"[Roles] {nameof(ActOnRoleFeedbackAsync)}: round {round} - continuation turn failed - {ex.GetType().Name}: {ex.Message}");
            onStreamEvent?.Invoke(new RemoteConversationStreamEvent
            {
                Kind = "role_failed",
                ErrorMessage = $"Continuing after role feedback failed: {ex.Message}"
            });
            return false;
        }
    }

    private List<RemoteConversationModelOption> BuildRemoteModelOptions()
    {
        // Live, so a provider that has been deleted or renamed stops being offered
        // rather than lingering in every picker until restart.
        return ConversationModelResolver.BuildModelOptions(CurrentConfig);
    }

    public void ClearConversation(string stateId)
    {
        AutomatonDebug.Log($"RemoteConversationService.ClearConversation: Entry - stateId={stateId}");
        if (string.IsNullOrWhiteSpace(stateId))
        {
            throw new InvalidOperationException("Conversation state id is required.");
        }

        var persistence = new ConversationPersistenceService(stateId);
        persistence.ClearState();
        AutomatonDebug.Log("RemoteConversationService.ClearConversation: Exiting - cleared");
    }

    /// <summary>
    /// Predicts the user's next message (SUGGESTREPLY.md). The request is the one the turn's
    /// last round trip sent - same saved messages, same goal digest on the same user message,
    /// same tools - with one instruction appended, so a local llama-server's prompt cache
    /// covers the whole conversation and only the reply and the instruction are new.
    /// Read-only: no turn lease is taken and nothing is saved, so it never holds up a send.
    /// </summary>
    public async Task<ReplySuggestionBody> SuggestNextUserMessageAsync(string stateId, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[ReplySuggestion] RemoteConversationService.SuggestNextUserMessageAsync: Entry - stateId={stateId}");
        if (string.IsNullOrWhiteSpace(stateId))
        {
            AutomatonDebug.LogWarning("[ReplySuggestion] RemoteConversationService.SuggestNextUserMessageAsync: Exit - no state id");
            return ReplySuggestionBody.Skipped("no conversation state id");
        }

        var state = await new ConversationPersistenceService(stateId).LoadStateAsync().ConfigureAwait(false);
        if (state?.Messages == null || state.Messages.Count == 0)
        {
            AutomatonDebug.Log($"[ReplySuggestion] RemoteConversationService.SuggestNextUserMessageAsync: Exit - stateId={stateId}, conversation not found or empty");
            return ReplySuggestionBody.Skipped("conversation not found or empty");
        }

        // The same normalisation a send applies before its first request, so the messages
        // sent here are the messages that were sent then.
        NormalizeConversationMessages(state.Messages);
        var notReady = ReplySuggestions.SkipReason(state.Messages);
        if (notReady != null)
        {
            AutomatonDebug.Log($"[ReplySuggestion] RemoteConversationService.SuggestNextUserMessageAsync: Exit - stateId={stateId}, skipped: {notReady}");
            return ReplySuggestionBody.Skipped(notReady);
        }

        var modelSelection = ResolveModelSelection(state);
        if (!modelSelection.Resolution.ProviderConfig.SuggestReplies)
        {
            AutomatonDebug.Log($"[ReplySuggestion] RemoteConversationService.SuggestNextUserMessageAsync: Exit - stateId={stateId}, provider '{modelSelection.ProviderKey}' has Suggest replies off");
            return ReplySuggestionBody.Skipped($"provider '{modelSelection.ProviderKey}' has Suggest replies off");
        }

        var toolContext = new ToolContext
        {
            SessionId = state.SessionId ?? string.Empty,
            MessageId = Guid.NewGuid().ToString(),
            Agent = string.IsNullOrWhiteSpace(state.Agent) ? "remote-chat" : state.Agent,
            Directory = state.Directory ?? string.Empty,
            Worktree = string.IsNullOrWhiteSpace(state.Worktree) ? state.Directory ?? string.Empty : state.Worktree,
            ProjectId = state.ProjectId,
            CancellationToken = cancellationToken,
            Messages = state.Messages,
            UIMessageCallback = _ => { }
        };

        var toolSchemas = await _conversationTurnProcessor.BuildRequestToolSchemasAsync(toolContext, _filterToolSchemas).ConfigureAwait(false);

        // Digest first, instruction second: the digest must land on the same user message it
        // was on in the turn's last request, or the cached prefix breaks at that message.
        var requestMessages = ReplySuggestions.BuildRequest(
            Automaton.Core.Services.RequestContext.RequestContextProviders.Apply(toolContext, toolSchemas.Keys));

        var thinkingOff = ReplySuggestions.CanTurnThinkingOff(modelSelection.Resolution.ProviderConfig, state.ReasoningEffort);
        var provider = thinkingOff
            ? _providerFactory.CreateProvider(
                modelSelection.ProviderKey,
                ReasoningEffortSettings.ApplyTo(modelSelection.Resolution.ProviderConfig, ReasoningEffortSettings.None))
            : modelSelection.Provider;
        var budget = ReplySuggestions.OutputBudget(thinkingOff, modelSelection.MaxOutputTokens);
        AutomatonDebug.Log($"[ReplySuggestion] RemoteConversationService.SuggestNextUserMessageAsync: asking {modelSelection.ProviderKey}:{modelSelection.ModelId} - stateId={stateId}, messages={requestMessages.Count}, tools={toolSchemas.Count}, thinkingOff={thinkingOff}, maxTokens={budget}");

        var started = System.Diagnostics.Stopwatch.StartNew();
        var response = await provider.GenerateResponseAsync(
            requestMessages,
            toolSchemas,
            modelSelection.ModelId,
            temperature: modelSelection.Runtime.Temperature,
            maxTokens: budget,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        started.Stop();

        AutomatonDebug.Log($"[ReplySuggestion] RemoteConversationService.SuggestNextUserMessageAsync: model answered - stateId={stateId}, ms={started.ElapsedMilliseconds}, textLength={response?.Text?.Length ?? 0}, reasoningLength={response?.Reasoning?.Length ?? 0}, toolCalls={response?.ToolCalls?.Count ?? 0}, finish='{response?.FinishReason}', tokensIn={response?.Usage?.InputTokens}, tokensOut={response?.Usage?.OutputTokens}");

        if (response == null)
        {
            return ReplySuggestionBody.Skipped("model returned no response");
        }

        if (response.ToolCalls is { Count: > 0 })
        {
            AutomatonDebug.Log($"[ReplySuggestion] RemoteConversationService.SuggestNextUserMessageAsync: Exit - stateId={stateId}, model called a tool ({response.ToolCalls[0].Tool}) instead of answering");
            return ReplySuggestionBody.Skipped("model called a tool instead of answering");
        }

        var suggestion = ReplySuggestions.Clean(response.Text, out var rejectedBecause);
        if (suggestion == null)
        {
            AutomatonDebug.Log($"[ReplySuggestion] RemoteConversationService.SuggestNextUserMessageAsync: Exit - stateId={stateId}, no suggestion: {rejectedBecause}");
            return ReplySuggestionBody.Skipped(rejectedBecause ?? "no suggestion");
        }

        AutomatonDebug.Log($"[ReplySuggestion] RemoteConversationService.SuggestNextUserMessageAsync: Exit - stateId={stateId}, suggestion='{suggestion}'");
        return new ReplySuggestionBody { Suggestion = suggestion };
    }

    /// <summary>How many requests must pass before a turn may be compacted mid-flight again.</summary>
    private const int MinRoundTripsBetweenMidTurnCompactions = 3;

    /// <param name="force">
    /// Compacts regardless of the local estimate. Set when the provider itself
    /// has rejected the payload for exceeding its context window: the estimate
    /// cannot see the serialized tool schemas, so it can sit under the trigger
    /// while the real request is over the limit.
    /// </param>
    private async Task<bool> CompressConversationIfNeededAsync(
        ToolContext context,
        ResolvedConversationModelSelection modelSelection,
        Action<RemoteConversationStreamEvent>? onStreamEvent,
        CancellationToken cancellationToken,
        bool force = false)
    {
        var estimatedTokens = CompressionSupport.EstimateTokens(context.Messages);
        var triggerTokens = modelSelection.CompressionSettings.GetCompressionTriggerTokens();

        AutomatonDebug.Log($"RemoteConversationService.CompressConversationIfNeededAsync: estimated={estimatedTokens}, trigger={triggerTokens}, force={force}");

        if (!force && estimatedTokens <= triggerTokens)
        {
            AutomatonDebug.Log("[CONTEXT] Not compacting as triggertokens: " + triggerTokens+ "  < estimatedTokens: " + estimatedTokens);
            return false;
        }

        AutomatonDebug.Log("[CONTEXT] RemoteConversationService.CompressConversationIfNeededAsync: Compression needed, invoking compressor");
        onStreamEvent?.Invoke(new RemoteConversationStreamEvent
        {
            Kind = "compaction_started",
            EstimatedTokens = estimatedTokens,
            TriggerTokens = triggerTokens
        });

        // `compaction_started` is what raises the client's "Compacting Context"
        // overlay, and `compaction_completed` is the only thing that dismisses it.
        // Compression can legitimately decline to do anything (nothing compressible
        // left, empty summary) or throw, so the completion event must be emitted on
        // every exit path — otherwise the overlay spins forever, and with the goal
        // scheduler injecting a fresh prompt every second it is re-raised on every
        // turn and the chat looks permanently stuck in compaction.
        var triggerTokensAtCompletion = triggerTokens;
        var applied = false;
        var outcome = CompactionOutcomes.Failed;
        string? outcomeError = null;

        // Compaction hands back a new list. The conversation state holds the old one, and
        // anything saved from the state before the turn ends would save the conversation as
        // it was before compacting - so the result is written back into the list both share.
        var shared = context.Messages;
        try
        {
            var result = await CompressionSupport.CompressAsync(
                context,
                modelSelection.CompressionSettings,
                force: force,
                buildFallbackSummary: (messages, settings, estTokens, trigTokens) =>
                    BuildFallbackSummary(messages, settings, estTokens, trigTokens) ?? string.Empty,
                buildSummaryAsync: async (messages, settings, estTokens, trigTokens, token) =>
                    await GenerateSummaryAsync(messages, settings, estTokens, trigTokens, modelSelection, token),
                cancellationToken).ConfigureAwait(false);

            if (shared != null && !ReferenceEquals(shared, context.Messages))
            {
                var compactedMessages = context.Messages.ToList();
                shared.Clear();
                shared.AddRange(compactedMessages);
                context.Messages = shared;
            }

            triggerTokensAtCompletion = result.TriggerTokens;
            applied = result.Applied;
            outcome = !result.Applied
                ? CompactionOutcomes.NotApplied
                : result.UsedFallback ? CompactionOutcomes.Stub : CompactionOutcomes.Summarised;
            outcomeError = result.SummaryError;
            AutomatonDebug.Log($"RemoteConversationService.CompressConversationIfNeededAsync: applied={result.Applied}, outcome={outcome}, summaryError={outcomeError ?? "(none)"}");
        }
        catch (Exception ex)
        {
            outcomeError = ex.Message;
            throw;
        }
        finally
        {
            // Re-estimate rather than trusting the result: CompressionOperationResult
            // reports the *pre*-compression estimate, so using it here made the
            // dialog's "tokens after" row echo the "tokens before" row.
            var finalTokens = CompressionSupport.EstimateTokens(context.Messages);
            AutomatonDebug.Log($"RemoteConversationService.CompressConversationIfNeededAsync: completing with finalTokens={finalTokens}");
            onStreamEvent?.Invoke(new RemoteConversationStreamEvent
            {
                Kind = "compaction_completed",
                EstimatedTokens = estimatedTokens,
                FinalTokens = finalTokens,
                TriggerTokens = triggerTokensAtCompletion,
                LimitTokens = modelSelection.CompressionSettings.ContextLimitTokens,
                CompactionOutcome = outcome,
                ErrorMessage = outcomeError
            });
        }

        return applied;
    }

    private async Task<string?> GenerateSummaryAsync(
        IReadOnlyList<Message> messages,
        ConversationCompressionSettings settings,
        int estimatedTokens,
        int triggerTokens,
        ResolvedConversationModelSelection modelSelection,
        CancellationToken cancellationToken)
    {
        if (messages.Count == 0)
        {
            return null;
        }

        var targetCharacters = settings.GetAdaptiveSummaryCharacterLimit();
        var promptMessages = new List<Message>
        {
            new()
            {
                Id = Guid.NewGuid().ToString(),
                Role = "system",
                Content =
                    "You compress older coding-assistant conversation history into a compact working-memory block for the same model to read later. " +
                    "Output only terse bullet lines with no markdown fence and no leading header. " +
                    "Collapse repetition into one bullet, drop filler wording, and keep exact file paths or settings when they matter. " +
                    "Do not invent facts."
            },
            new()
            {
                Id = Guid.NewGuid().ToString(),
                Role = "user",
                Content =
                    $"Compact the following older conversation into a concise summary the assistant can rely on later. " +
                    $"Estimated tokens at compaction: {estimatedTokens}. Safe threshold: {triggerTokens}. " +
                    $"Stay under {targetCharacters} characters total. If a detail is repetitive or low value, omit it.\n\n" +
                    BuildCompressionTranscript(messages, settings)
            }
        };

        // Asked for without thinking where the endpoint allows it, and with no reply limit of
        // its own. The limit used to be the summary's size in tokens (500), which a model that
        // reasons first spent entirely on reasoning: the reply came back empty and the stub
        // fallback became the chapter. The prompt already names the size and the reply is
        // clipped to it below, so the limit bought nothing.
        var withoutThinking = ReasoningEffortSettings.WithThinkingOff(modelSelection.EffectiveConfig);
        var provider = withoutThinking != null
            ? _providerFactory.CreateProvider(modelSelection.ProviderKey, withoutThinking)
            : modelSelection.Provider;
        AutomatonDebug.Log($"RemoteConversationService.GenerateSummaryAsync: {modelSelection.ProviderKey}:{modelSelection.ModelId}, thinking {(withoutThinking != null ? "off" : "left as the chat has it")}");

        var response = await provider.GenerateResponseAsync(
            promptMessages,
            new Dictionary<string, JsonSchema>(),
            modelSelection.ModelId,
            temperature: 0.1,
            maxTokens: modelSelection.MaxOutputTokens ?? modelSelection.Runtime.MaxTokens,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(response.Text))
        {
            AutomatonDebug.LogWarning($"RemoteConversationService.GenerateSummaryAsync: the summariser returned no text ({response.Reasoning?.Length ?? 0} reasoning characters); the chapter will be the fallback stub, not a summary");
        }

        return ClampCompressionResponse(response.Text, targetCharacters);
    }

    private static string? BuildFallbackSummary(
        IReadOnlyList<Message> messages,
        ConversationCompressionSettings settings,
        int estimatedTokens,
        int triggerTokens)
    {
        if (messages.Count == 0)
        {
            return null;
        }

        var recentMessages = messages
            .Where(m => m.Role is "user" or "assistant")
            .TakeLast(4)
            .ToList();

        if (recentMessages.Count == 0)
        {
            return null;
        }

        var lines = new List<string> { "[Compressed conversation summary]" };
        lines.Add($"TOK {estimatedTokens}>{triggerTokens}; older ctx compacted.");
        lines.Add(string.Empty);
        lines.Add("Recent messages:");
        foreach (var message in recentMessages)
        {
            var preview = message.Content?.Length > 100
                ? message.Content[..100] + "..."
                : message.Content ?? "(empty)";
            lines.Add($"- {message.Role}: {preview}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string BuildCompressionTranscript(
        IReadOnlyList<Message> messages,
        ConversationCompressionSettings settings)
    {
        return CompressionSupport.BuildCompressionTranscript(messages, settings);
    }

    private static string ClampCompressionResponse(string? text, int maxCharacters)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return text.Length <= maxCharacters
            ? text
            : text[..(maxCharacters - 3)] + "...";
    }

    /// <summary>
    /// The provider configuration as it stands right now, not as it stood when
    /// this service was built.
    /// </summary>
    /// <remarks>
    /// <see cref="_appConfig"/> is captured once, at construction, and this host
    /// outlives every settings change made after it. Reading it directly means a
    /// provider that has since been renamed, disabled, re-pointed or given a
    /// corrected API key is still resolved from the values it had at startup - so
    /// an edited key keeps producing 401s, and deleted providers keep appearing
    /// in the model list, until Automaton is restarted. Reading through the
    /// config service instead makes an edit take effect on the next turn.
    /// <para>
    /// This is the same reasoning already applied to role execution, which reads
    /// the live config for exactly this reason.
    /// </para>
    /// </remarks>
    private AppConfig CurrentConfig => _configService?.LoadOrCreateConfig() ?? _appConfig;

    private ResolvedConversationModelSelection ResolveModelSelection(ConversationState state)
    {
        AutomatonDebug.Log($"[RemoteConversationService] Enter {nameof(ResolveModelSelection)} - selectedProviderKey='{state?.SelectedProviderKey}', selectedModelId='{state?.SelectedModelId}'");

        if (state == null)
        {
            throw new ArgumentNullException(nameof(state));
        }

        // Loaded once per turn and passed down, so a turn resolves against one
        // consistent view rather than re-reading between decisions.
        var config = CurrentConfig;

        // The picker's labels come from this same resolver. That is the point: the
        // two used to disagree, and the legacy Llm.Provider field quietly won here
        // while the Settings screen's "Default" tick won there.
        var resolution = ConversationModelResolver.Resolve(config, state.SelectedProviderKey, state.SelectedModelId);

        if (resolution.Substituted)
        {
            AutomatonDebug.LogWarning(
                $"[RemoteConversationService] {nameof(ResolveModelSelection)}: SUBSTITUTED - {resolution.SubstitutionReason}; running {resolution.ProviderKey}:{resolution.ModelId} at {resolution.BaseUrl ?? "(no base url)"}");
        }

        // The chat's own thinking level rides on a copy of the provider config, so a chat
        // that was set to think hard keeps doing so when it is driven from another device.
        var effectiveConfig = ReasoningEffortSettings.ApplyTo(resolution.ProviderConfig, state.ReasoningEffort);

        AutomatonDebug.Log(
            $"[RemoteConversationService] Exit {nameof(ResolveModelSelection)} - {resolution.Describe()}, maxContextTokens={resolution.ProviderConfig.MaxContextTokens}, reasoningEffort={state.ReasoningEffort ?? "(provider default)"}");

        return new ResolvedConversationModelSelection(
            resolution.ProviderKey,
            resolution.ModelId,
            _providerFactory.CreateProvider(resolution.ProviderKey, effectiveConfig),
            BuildCompressionSettings(effectiveConfig),
            resolution,
            effectiveConfig.MaxOutputTokens,
            effectiveConfig,
            config,
            _bindTurn == null ? _llmConfig : JsonSerializer.Deserialize<LlmConfig>(JsonSerializer.Serialize(_llmConfig))!);
    }

    private static void NormalizeConversationMessages(List<Message> messages)
    {
        NormalizeSystemMessages(messages);
        MoveToolResultsAfterAssistantCalls(messages);
        RemoveAdjacentDuplicateUserMessages(messages);
    }

    private static void NormalizeSystemMessages(List<Message> messages)
    {
        var systemMessages = messages
            .Where(message => string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (systemMessages.Count <= 1)
        {
            return;
        }

        var systemMessageToKeep = systemMessages.Last();

        // The one that is kept may be a bare prompt added after the one holding the
        // compaction summary; dropping the others must not drop the summary with them.
        if (CompressionSupport.ExtractSummaryBlock(systemMessageToKeep.Content) == null)
        {
            systemMessageToKeep.Content = CompressionSupport.AdoptSummary(
                systemMessageToKeep.Content,
                systemMessages.Take(systemMessages.Count - 1).Select(message => message.Content));
        }

        messages.RemoveAll(message => string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase));
        messages.Insert(0, systemMessageToKeep);
    }

    private static void MoveToolResultsAfterAssistantCalls(List<Message> messages)
    {
        var toolMessagesByCallId = messages
            .Where(IsToolMessage)
            .Select(message => new
            {
                Message = message,
                CallId = GetPrimaryToolCallId(message)
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.CallId))
            .GroupBy(item => item.CallId!, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => new Queue<Message>(group.Select(item => item.Message)),
                StringComparer.Ordinal);

        if (toolMessagesByCallId.Count == 0)
        {
            return;
        }

        var reordered = new List<Message>(messages.Count);
        var placedToolMessages = new HashSet<Message>(ReferenceEqualityComparer.Instance);

        foreach (var message in messages)
        {
            if (IsToolMessage(message))
            {
                continue;
            }

            reordered.Add(message);

            if (!string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var callId in GetAssistantToolCallIds(message))
            {
                if (!toolMessagesByCallId.TryGetValue(callId, out var toolMessages))
                {
                    continue;
                }

                while (toolMessages.Count > 0)
                {
                    var toolMessage = toolMessages.Dequeue();
                    reordered.Add(toolMessage);
                    placedToolMessages.Add(toolMessage);
                }
            }
        }

        foreach (var message in messages.Where(IsToolMessage))
        {
            if (!placedToolMessages.Contains(message))
            {
                reordered.Add(message);
            }
        }

        messages.Clear();
        messages.AddRange(reordered);
    }

    private static void RemoveAdjacentDuplicateUserMessages(List<Message> messages)
    {
        for (var i = messages.Count - 1; i > 0; i--)
        {
            var current = messages[i];
            var previous = messages[i - 1];
            if (string.Equals(current.Role, "user", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(previous.Role, "user", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(current.Content?.Trim(), previous.Content?.Trim(), StringComparison.Ordinal))
            {
                messages.RemoveAt(i);
            }
        }
    }

    private static bool IsToolMessage(Message message)
    {
        return string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetPrimaryToolCallId(Message message)
    {
        return message.Parts?
            .Select(part => part.CallId)
            .FirstOrDefault(callId => !string.IsNullOrWhiteSpace(callId));
    }

    private static IEnumerable<string> GetAssistantToolCallIds(Message message)
    {
        return message.Parts?
            .Where(part => string.Equals(part.Type, "tool", StringComparison.OrdinalIgnoreCase))
            .Select(part => part.CallId)
            .Where(callId => !string.IsNullOrWhiteSpace(callId))
            .Cast<string>() ?? [];
    }

    /// <summary>
    /// Tells every viewer how full the context is, before each model request of a turn. The
    /// chat is saved only when a turn starts and ends, so without this the context ring sat
    /// still through a long run of tool calls and then jumped. Measured over the messages
    /// about to be sent - tool results as the model gets them - with the settings compaction
    /// uses, so it is the same figure the turn-end transcript reports.
    /// </summary>
    private static void RaiseLiveContextUsage(string stateId, ToolContext? context, ConversationCompressionSettings settings, int roundTrip)
    {
        if (string.IsNullOrWhiteSpace(stateId) || context?.Messages == null)
        {
            return;
        }

        try
        {
            var usage = RemoteConversationTranscript.BuildContextUsage(context.Messages, settings);
            AutomatonDebug.Log($"[ContextUsage] RemoteConversationService.RaiseLiveContextUsage: {stateId} round trip {roundTrip} - {usage.Replace(Environment.NewLine, " | ")}");
            SystemEvents.RaiseConversationContextUsage(new ConversationContextUsageEventInfo(stateId, usage));
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[ContextUsage] RemoteConversationService.RaiseLiveContextUsage: {stateId} - {ex.GetType().Name}: {ex.Message}");
        }
    }

    private ConversationCompressionSettings BuildCompressionSettings(ProviderConfig providerConfig)
    {
        AutomatonDebug.Log($"[RemoteConversationService] BuildCompressionSettings: MaxContextTokens={providerConfig.MaxContextTokens}, fallback ContextLimitTokens={_compressionSettings.ContextLimitTokens}");
        return new ConversationCompressionSettings
        {
            ContextLimitTokens = providerConfig.MaxContextTokens ?? _compressionSettings.ContextLimitTokens,
            RecentMessagesToKeep = _compressionSettings.RecentMessagesToKeep,
            SummaryMaxCharacters = _compressionSettings.SummaryMaxCharacters
        };
    }

    private sealed record ResolvedConversationModelSelection(
        string ProviderKey,
        string ModelId,
        AI.Interfaces.IAIProvider Provider,
        ConversationCompressionSettings CompressionSettings,
        ConversationModelResolution Resolution,
        int? MaxOutputTokens,
        ProviderConfig EffectiveConfig,
        AppConfig Configuration,
        LlmConfig Runtime);
}
