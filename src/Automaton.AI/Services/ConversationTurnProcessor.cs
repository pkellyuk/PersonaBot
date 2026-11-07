using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Music;
using Automaton.Core.Services;
using System.Text.RegularExpressions;

namespace Automaton.AI.Services;

public sealed class ConversationTurnProcessor
{
    private readonly IAIProvider _aiProvider;
    private readonly IToolRegistry _toolRegistry;
    private readonly LlmConfig _llmConfig;
    private readonly AppConfig _appConfig;

    // Read each turn for the switches a person flips while chats are running (Offer to chats on the
    // Images page, Music on). _appConfig is a snapshot from when this process started, so a chat
    // host that was already up would otherwise never offer a tool turned on after it started.
    private readonly IConfigService? _configService;
    private readonly LoopDetector _loopDetector;
    private int _ungroundedToolResponseNudgeCount;
    private int _toolOrderingRecoveryCount;
    private int _transientRetryCount;
    private int _truncationRecoveryCount;
    private int _autoContinueCount;
    private int _contextOverflowRecoveryCount;
    private int _streamingLoopAbortCount;

    private const int MaxToolOrderingRecoveries = 2;

    // Truncation retries are capped low: each one costs a full max_tokens
    // generation, and a model that burns its whole budget twice running will
    // keep doing so until the budget itself is raised.
    private const int MaxTruncationRecoveries = 2;
    private const int MaxAutoContinues = 2;

    /// <summary>Consecutive empty provider responses tolerated before the turn gives up.</summary>
    private const int MaxNullResponseRetries = 3;

    private int _nullResponseRetryCount;

    /// <summary>
    /// Times in a row the model wrote a tool call as text instead of making it, before the turn
    /// is allowed to end. Reset by any response that carries a real call.
    /// </summary>
    private const int MaxToolCallAsTextNudges = 3;

    private int _toolCallAsTextNudgeCount;

    /// <summary>
    /// The output cap in force for this turn: the model's own setting when it has one,
    /// otherwise the global default. Held per turn so the truncation messages quote the
    /// number that was actually sent rather than the global one.
    /// </summary>
    private int? _effectiveMaxOutputTokens;

    // Each context-overflow recovery runs a full summarization pass, so this is
    // capped tightly. Two failures mean the pinned recent tail alone overflows
    // the window, which compaction cannot fix.
    private const int MaxContextOverflowRecoveries = 2;

    /// <summary>
    /// How many times a single user turn may have its stream aborted for looping
    /// before the turn fails outright. A model that spirals three times running is
    /// stuck on the task itself, and further nudges only burn tokens.
    /// </summary>
    private const int MaxStreamingLoopAborts = 2;

    private static readonly Regex UserLikelyRequiresToolPattern = new(
        @"\b(implement|fix|change|update|modify|edit|write|create|document|save|delete|remove|rename|move|copy|read|open|inspect|look\s+at|check|search|find|grep|run|build|test|execute|ssh|familiarize)\b|[A-Za-z]:\\|/[\w.-]+/|\b[\w.-]+\.(cs|md|txt|json|xml|yml|yaml|sql|log|sln|csproj|props|targets|config)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // The claim this guard exists to catch is "I did X" - the model reporting work it
    // never performed. The bare verbs alone are not that claim: any prose answer about a
    // log says "found", "checked", "completed" or "read" while describing what the log
    // shows, and matching those rejected good answers (29 Aug 2026, twice). So the verb
    // has to be bound to a first-person subject, or stated as a completed passive.
    private static readonly Regex AssistantClaimsToolWorkPattern = new(
        @"\b(?:I|I(?:'ve|’ve)|I\s+have)\s+(?:just\s+|already\s+|now\s+|gone\s+ahead\s+and\s+)?(?:created|updated|modified|edited|wrote|written|saved|deleted|removed|renamed|moved|copied|read|checked|inspected|searched|ran|executed|built|tested|opened|fetched|downloaded)\b" +
        @"|\bhas\s+been\s+(?:created|updated|modified|edited|written|saved|deleted|removed|renamed|moved|copied|built|executed)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UserContinuationPattern = new(
        @"^\s*(continue|carry\s+on|go\s+on|proceed|keep\s+going|yes|ok|okay|yep|please\s+do)\s*[.!?]*\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AssistantPromisesToolWorkPattern = new(
        @"\b(let\s+me|i(?:'ll| will| need to| should| am going to|'m going to))\b.{0,160}\b(find|finding|search|explor\w*|inspect|read|open|look\s+at|check|run|execute|build|test|write|create|edit|modify|update|document|familiarize)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public ConversationTurnProcessor(
        IAIProvider aiProvider,
        IToolRegistry toolRegistry,
        LlmConfig llmConfig,
        AppConfig appConfig,
        IConfigService? configService = null)
    {
        if (llmConfig == null)
        {
            throw new ArgumentNullException(nameof(llmConfig));
        }
        
        AutomatonDebug.Log("ConversationTurnProcessor: Constructor entry");
        _aiProvider = aiProvider;
        _toolRegistry = toolRegistry;
        _llmConfig = llmConfig;
        _appConfig = appConfig;
        _configService = configService;
        _loopDetector = new LoopDetector();
        AutomatonDebug.Log($"ConversationTurnProcessor: Constructor exit - model={_llmConfig.Model}");
    }

    public async Task ProcessAsync(
        ToolContext context,
        ConversationTurnProcessorHooks? hooks = null,
        CancellationToken cancellationToken = default)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        // Watch the callbacks through which a turn is told to stop for the human. The tool that
        // called one may swallow what it threw, so the halt is recorded here and acted on after
        // that tool call, whatever the tool did with it.
        var halt = new TurnHalt();
        var originalPermission = context.AskPermissionCallback;
        var originalQuestion = context.AskQuestionCallback;
        if (originalPermission != null)
        {
            context.AskPermissionCallback = async request =>
            {
                try
                {
                    await originalPermission(request).ConfigureAwait(false);
                }
                catch (ConversationTurnHaltException ex)
                {
                    halt.Record(ex, $"permission for {request?.Permission}");
                    throw;
                }
            };
        }

        if (originalQuestion != null)
        {
            context.AskQuestionCallback = async request =>
            {
                try
                {
                    return await originalQuestion(request).ConfigureAwait(false);
                }
                catch (ConversationTurnHaltException ex)
                {
                    halt.Record(ex, "a question for the human");
                    throw;
                }
            };
        }

        try
        {
            await ProcessTurnAsync(context, hooks, halt, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            context.AskPermissionCallback = originalPermission;
            context.AskQuestionCallback = originalQuestion;
        }
    }

    private async Task ProcessTurnAsync(
        ToolContext context,
        ConversationTurnProcessorHooks? hooks,
        TurnHalt halt,
        CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"ConversationTurnProcessor.ProcessAsync: Entry - messageCount={context.Messages?.Count ?? 0}");
        hooks ??= new ConversationTurnProcessorHooks();
        var toolSchemas = await BuildRequestToolSchemasAsync(context, hooks.FilterToolSchemas).ConfigureAwait(false);

        _loopDetector.Reset(); // Fresh turn — reset nudge counter.
        _ungroundedToolResponseNudgeCount = 0;
        _toolOrderingRecoveryCount = 0;
        _transientRetryCount = 0;
        _truncationRecoveryCount = 0;
        _autoContinueCount = 0;
        _contextOverflowRecoveryCount = 0;
        _streamingLoopAbortCount = 0;
        _nullResponseRetryCount = 0;
        _toolCallAsTextNudgeCount = 0;

        // A fresh turn thinks again: the suppression is a recovery within one turn, not a
        // setting the user chose.
        hooks.SuppressThinking = false;
        _effectiveMaxOutputTokens = hooks.MaxOutputTokens ?? _llmConfig.MaxTokens;

        // The round-trip budget is a runaway guard, not a measure of how long a job is
        // allowed to take. A computer-use task spends two or three round trips per click,
        // so 80 runs out in the middle of real work and the turn simply ended with a note
        // asking the human to type "continue" — which is what "the model just stopped for
        // no reason" looks like from the outside. While the model is still driving tools
        // the budget is refilled instead; a model going in circles is still stopped by the
        // loop detectors, which is what the guard was actually for.
        var budget = hooks.MaxToolRoundTripsPerUserMessage;
        var refills = 0;

        for (var roundTrip = 0; roundTrip < budget; roundTrip++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AutomatonDebug.Log($"ConversationTurnProcessor.ProcessAsync: RoundTrip {roundTrip}");
            if (hooks.BeforeRoundTripAsync != null)
            {
                await hooks.BeforeRoundTripAsync(context, roundTrip, cancellationToken).ConfigureAwait(false);
            }

            if (roundTrip == 0 && context.Messages != null && ShouldInjectPendingToolIntentNudge(context.Messages, toolSchemas))
            {
                var pendingNudge = BuildPendingToolIntentNudge();
                context.Messages.Add(new Message
                {
                    Id = Guid.NewGuid().ToString(),
                    Role = "user",
                    Content = pendingNudge
                });

                AutomatonDebug.Log("ConversationTurnProcessor.ProcessAsync: Injected pending tool-intent nudge before model request");
            }

            // --- Tool-call loop detection ---
            // Runs before the text checks and independently of the nudge budget: a model
            // repeating one tool call emits no text for those checks to score, so they
            // report "no loop" indefinitely while the round-trip budget drains.
            if (roundTrip > 0)
            {
                var repeatCount = _loopDetector.CountRepeatedTrailingToolCalls(context.Messages!, out var repeatedSignature);

                if (repeatCount >= LoopDetector.ToolCallRepeatAbortThreshold)
                {
                    var error = $"The model made the identical tool call {repeatCount} times in a row and made no progress: {repeatedSignature}. " +
                                "Stopping the turn. This usually means the tool result is not reaching the model - check the provider log for dropped tool calls.";
                    AutomatonDebug.LogError($"ConversationTurnProcessor.ProcessAsync: RoundTrip={roundTrip} {error}");
                    hooks.OnTurnIncomplete?.Invoke(error);
                    return;
                }

                if (repeatCount >= LoopDetector.ToolCallRepeatNudgeThreshold)
                {
                    AutomatonDebug.LogWarning($"ConversationTurnProcessor.ProcessAsync: RoundTrip={roundTrip} nudging after {repeatCount} identical tool calls: {repeatedSignature}");
                    context.Messages!.Add(new Message
                    {
                        Id = Guid.NewGuid().ToString(),
                        Role = "user",
                        Content = LoopDetector.BuildToolCallLoopNudge(repeatedSignature, repeatCount)
                    });
                }
            }

            // --- Loop detection: check if the model is stuck repeating itself ---
            if (roundTrip > 0) // Skip the first round — nothing to compare yet.
            {
                var nudge = _loopDetector.DetectAndNudge(context.Messages!);
                if (nudge != null)
                {
                    AutomatonDebug.Log($"[LoopDetector] Loop detected at roundTrip {roundTrip}, injecting nudge");
                    context.Messages!.Add(new Message
                    {
                        Id = Guid.NewGuid().ToString(),
                        Role = "user",
                        Content = nudge
                    });
                }
            }

            var response = await GenerateResponseWithRecoveryAsync(context, toolSchemas, hooks, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            if (response == null)
            {
                // A provider hiccup used to end the whole turn on the spot. Wait a moment
                // and ask again instead: a dropped connection in the middle of a task is
                // precisely where giving up is the wrong answer. The retry still spends a
                // round trip, so a provider that is genuinely down cannot spin here.
                if (_nullResponseRetryCount < MaxNullResponseRetries)
                {
                    _nullResponseRetryCount++;
                    var backoff = hooks.NullResponseRetryDelay * _nullResponseRetryCount;

                    AutomatonDebug.LogWarning($"ConversationTurnProcessor.ProcessAsync: RoundTrip={roundTrip} provider returned no response, retrying in {backoff.TotalSeconds:0}s ({_nullResponseRetryCount}/{MaxNullResponseRetries})");
                    hooks.OnTurnIncomplete?.Invoke($"The provider returned no response — retrying in {backoff.TotalSeconds:0}s ({_nullResponseRetryCount}/{MaxNullResponseRetries}).");

                    await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                AutomatonDebug.LogError($"ConversationTurnProcessor.ProcessAsync: Response is null after {MaxNullResponseRetries} retries, stopping the turn");
                hooks.OnTurnIncomplete?.Invoke($"The provider returned no response {MaxNullResponseRetries + 1} times in a row, so the turn stopped early.");
                break;
            }

            if (context.Messages == null)
            {
                throw new InvalidOperationException("Messages list is null.");
            }

            // The stream was cut short mid-spiral. The partial response is kept so
            // the user can see what the model was doing, but it carries no tool
            // calls and answers nothing, so the turn cannot simply continue from
            // it — either nudge onto a different approach or stop.
            if (response.LoopAborted)
            {
                AutomatonDebug.LogWarning($"ConversationTurnProcessor.ProcessAsync: RoundTrip={roundTrip} aborted mid-stream as a loop. {response.LoopAbortDiagnosis}");
                context.Messages.Add(ConversationMessageFactory.CreateAssistantMessage(
                    response,
                    hooks.CreateAssistantMessageId?.Invoke()));

                // The aborted response terminates its assistant message the same
                // way a no-tool-call response does, so the UI needs the same
                // finalization — otherwise the live streaming message is never
                // closed and the next round trip's deltas append to it.
                hooks.AfterAssistantResponse?.Invoke(response);
                hooks.OnStreamingLoopAborted?.Invoke(response, response.LoopAbortDiagnosis ?? "unknown");

                if (_streamingLoopAbortCount >= MaxStreamingLoopAborts)
                {
                    // Out of nudges. The spiral lives entirely in the reasoning channel -
                    // "Let me go. Let me check the file and update. Brief." several hundred
                    // times - so rather than fail the turn, take the channel away and ask
                    // again. A model that cannot think its way out of a loop usually answers
                    // the question fine when it is not thinking.
                    if (!hooks.SuppressThinking)
                    {
                        hooks.SuppressThinking = true;
                        _streamingLoopAbortCount++;

                        AutomatonDebug.LogWarning(
                            $"ConversationTurnProcessor.ProcessAsync: looped mid-response {_streamingLoopAbortCount} times; retrying with thinking off. Last detection: {response.LoopAbortDiagnosis}");
                        hooks.OnTurnIncomplete?.Invoke(
                            "The model kept repeating itself while thinking, so the rest of this turn runs with thinking switched off.");

                        context.Messages.Add(new Message
                        {
                            Id = Guid.NewGuid().ToString(),
                            Role = "user",
                            Content = "[SYSTEM] Thinking has been switched off for this turn because it was repeating itself. " +
                                      "Answer directly, or make the tool call, without reasoning it through first."
                        });

                        continue;
                    }

                    // Already thinking-free and still looping: nothing left to take away.
                    var error = $"The model looped mid-response {_streamingLoopAbortCount + 1} times and was stopped each time, including with thinking off. Last detection: {response.LoopAbortDiagnosis}.";
                    AutomatonDebug.LogError($"ConversationTurnProcessor.ProcessAsync: {error}");
                    hooks.OnAssistantResponseRejected?.Invoke(response, error);
                    throw new InvalidOperationException(error);
                }

                _streamingLoopAbortCount++;
                context.Messages.Add(new Message
                {
                    Id = Guid.NewGuid().ToString(),
                    Role = "user",
                    Content = LoopDetector.BuildStreamingAbortNudge(response.LoopAbortDiagnosis)
                });

                continue;
            }

            // The model hit its output token limit rather than choosing to stop.
            // Automatic recovery has already been tried and exhausted inside
            // GenerateResponseWithRecoveryAsync by the time a truncated response
            // reaches here, so say so out loud: this is the failure that used to
            // present as the assistant silently stopping mid-conversation.
            // Control flow is deliberately unchanged — a truncated response that
            // still carries tool calls is processed normally below.
            if (response.Truncated)
            {
                AutomatonDebug.LogWarning($"ConversationTurnProcessor.ProcessAsync: RoundTrip={roundTrip} response truncated at the token limit (maxTokens={_effectiveMaxOutputTokens}), textChars={response.Text?.Length ?? 0}, reasoningChars={response.Reasoning?.Length ?? 0}, toolCalls={response.ToolCalls.Count}");
                // Asking the person to type "continue" is only worth doing when
                // the turn is genuinely over. A response with no tool calls is
                // picked up below and continued automatically instead.
                var willAutoContinue = response.ToolCalls.Count == 0 && _autoContinueCount < MaxAutoContinues;
                hooks.OnTurnIncomplete?.Invoke(willAutoContinue
                    ? $"Output limit reached ({_effectiveMaxOutputTokens} tokens) — continuing automatically ({_autoContinueCount + 1}/{MaxAutoContinues})."
                    : $"The model reached its output token limit ({_effectiveMaxOutputTokens} tokens) before finishing this response. " +
                      "The reply above is cut short — send \"continue\" to carry on, or raise the max tokens setting if this keeps happening.");
            }

            var hasToolCalls = response.ToolCalls.Count > 0;
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ProcessAsync: RoundTrip={roundTrip}, hasToolCalls={hasToolCalls}, response.Text Length={response.Text?.Length ?? 0}");
            if (hooks.EnforceToolUseGrounding &&
                !hasToolCalls &&
                IsUngroundedToolResponse(context.Messages, response, toolSchemas, roundTrip))
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ProcessAsync: Response flagged as ungrounded, nudging model");
                if (_ungroundedToolResponseNudgeCount >= 2)
                {
                    var error = "The model repeatedly answered without the required tool call. Try again, or switch to a model/provider with reliable tool-call support.";
                    hooks.OnAssistantResponseRejected?.Invoke(response, error);
                    throw new InvalidOperationException(error);
                }

                var nudge = BuildUngroundedToolResponseNudge();
                _ungroundedToolResponseNudgeCount++;
                hooks.OnAssistantResponseRejected?.Invoke(response, nudge);
                context.Messages.Add(new Message
                {
                    Id = Guid.NewGuid().ToString(),
                    Role = "user",
                    Content = nudge
                });

                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ProcessAsync: Added ungrounded tool nudge to messages, role=user, content starts with: {nudge.Substring(0, Math.Min(80, nudge.Length))}");
                continue;
            }
            else if (!hasToolCalls)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] ProcessAsync: Response has no tool calls but was NOT flagged as ungrounded");
            }

            context.Messages.Add(ConversationMessageFactory.CreateAssistantMessage(
                response,
                hooks.CreateAssistantMessageId?.Invoke()));

            if (!hasToolCalls)
            {
                hooks.AfterAssistantResponse?.Invoke(response);
            }

            if (!hasToolCalls)
            {
                // A truncated response with nothing further to do is a sentence
                // stopped mid-flight, and it used to be the person's job to type
                // "continue". Ask for the rest of it instead.
                //
                // This appends rather than retries. The visible text has already
                // been streamed and committed to the transcript, which is exactly
                // why GenerateResponseWithRecoveryAsync leaves this case alone -
                // regenerating would stack a second attempt on top of the first.
                if (response.Truncated && _autoContinueCount < MaxAutoContinues)
                {
                    _autoContinueCount++;
                    AutomatonDebug.LogWarning($"ConversationTurnProcessor.ProcessAsync: RoundTrip={roundTrip} response truncated with no tool calls, continuing automatically ({_autoContinueCount}/{MaxAutoContinues}), cut-off tool calls=[{string.Join(", ", response.TruncatedToolCalls)}]");

                    context.Messages.Add(new Message
                    {
                        Id = Guid.NewGuid().ToString(),
                        Role = "user",
                        Content = response.TruncatedToolCalls.Count > 0
                            ? BuildTruncatedToolCallNudge(response.TruncatedToolCalls, _effectiveMaxOutputTokens)
                            : BuildAutoContinueNudge()
                    });

                    continue;
                }

                // The model wrote its tool call out as text - usually inside its thinking - so
                // the server parsed no call, nothing ran, and the response looks like a finished
                // turn with nothing to say. Tell it, rather than stopping in silence.
                if (!response.Truncated && WroteToolCallAsText(response) && _toolCallAsTextNudgeCount < MaxToolCallAsTextNudges)
                {
                    _toolCallAsTextNudgeCount++;
                    AutomatonDebug.LogWarning($"ConversationTurnProcessor.ProcessAsync: RoundTrip={roundTrip} the model wrote a tool call as text (textChars={response.Text?.Length ?? 0}, reasoningChars={response.Reasoning?.Length ?? 0}); nothing ran, asking it to make the call ({_toolCallAsTextNudgeCount}/{MaxToolCallAsTextNudges})");
                    hooks.OnTurnIncomplete?.Invoke($"The model wrote a tool call inside its thinking, so it did not run — asking it to make the call properly ({_toolCallAsTextNudgeCount}/{MaxToolCallAsTextNudges}).");

                    context.Messages.Add(new Message
                    {
                        Id = Guid.NewGuid().ToString(),
                        Role = "user",
                        Content = BuildToolCallAsTextNudge()
                    });

                    continue;
                }

                // Thinking and nothing else: no answer, no call. On 3 Oct 2026 Qwen repeated "I
                // need to look into this more. Let me check the details." forty times in its
                // thinking and stopped, and the chat ended without a word. That is not a
                // finished turn, so it shares the count above.
                if (!response.Truncated && ThoughtButDidNotAnswer(response) && _toolCallAsTextNudgeCount < MaxToolCallAsTextNudges)
                {
                    _toolCallAsTextNudgeCount++;
                    AutomatonDebug.LogWarning($"ConversationTurnProcessor.ProcessAsync: RoundTrip={roundTrip} the response was thinking only (reasoningChars={response.Reasoning?.Length ?? 0}), no answer and no tool call; asking the model to act ({_toolCallAsTextNudgeCount}/{MaxToolCallAsTextNudges})");
                    hooks.OnTurnIncomplete?.Invoke($"The model thought but gave no answer and made no tool call — asking it to carry on ({_toolCallAsTextNudgeCount}/{MaxToolCallAsTextNudges}).");

                    context.Messages.Add(new Message
                    {
                        Id = Guid.NewGuid().ToString(),
                        Role = "user",
                        Content = BuildThinkingOnlyNudge()
                    });

                    continue;
                }

                AutomatonDebug.Log("ConversationTurnProcessor.ProcessAsync: No tool calls, breaking");
                break;
            }

            AutomatonDebug.Log($"ConversationTurnProcessor.ProcessAsync: {response.ToolCalls.Count} tool call(s) this round trip");

            // The continues are there to stop a model that keeps running into the limit, not to
            // ration a long turn: one that got a whole response out has recovered, so a later
            // cut-off in the same turn gets its own continues rather than what was left over.
            _toolCallAsTextNudgeCount = 0;
            if (!response.Truncated && _autoContinueCount > 0)
            {
                AutomatonDebug.Log($"ConversationTurnProcessor.ProcessAsync: RoundTrip={roundTrip} completed within the output limit, automatic continues reset (were {_autoContinueCount}/{MaxAutoContinues})");
                _autoContinueCount = 0;
            }

            for (var callIndex = 0; callIndex < response.ToolCalls.Count; callIndex++)
            {
                var toolCall = response.ToolCalls[callIndex];
                // Logged rather than thrown silently: when Stop appears not to work, the
                // question is whether the loop ever saw the cancellation, and a bare
                // ThrowIfCancellationRequested leaves no trace of the moment it did.
                if (cancellationToken.IsCancellationRequested)
                {
                    AutomatonDebug.LogWarning($"[STOP] ConversationTurnProcessor.ProcessAsync: cancellation observed, abandoning remaining tool call(s) at tool={toolCall.Tool}");
                }

                cancellationToken.ThrowIfCancellationRequested();
                AutomatonDebug.Log($"ConversationTurnProcessor.ProcessAsync: Processing tool call - tool={toolCall.Tool}, id={toolCall.Id}");
                hooks.OnToolCallStarting?.Invoke(toolCall);

                // Offered no tools, a model can still write a call. On a guest's turn it is
                // answered as an error and never reaches the registry.
                if (context.Guest != null)
                {
                    AutomatonDebug.LogWarning($"ConversationTurnProcessor.ProcessAsync: refused tool call {toolCall.Tool} on guest '{context.Guest.GuestName}'s turn");
                    var refusal = new InvalidOperationException("No tools can be used while a guest is talking. Reply in words.");
                    context.Messages.Add(ConversationMessageFactory.CreateToolErrorMessage(toolCall, refusal, "Error: " + refusal.Message));
                    hooks.OnToolCallFailed?.Invoke(toolCall, refusal);
                    continue;
                }

                // A group chat member's chat turn may use its read-only allowlist and pass,
                // nothing else; a model can still write a call it was not offered.
                if (context.GroupTurn != null)
                {
                    if (string.Equals(toolCall.Tool, Automaton.Core.Services.GroupChat.GroupChatToolPolicy.PassToolId, StringComparison.OrdinalIgnoreCase) &&
                        context.GroupTurn.MayPass)
                    {
                        AutomatonDebug.Log($"[GROUPCHAT] ConversationTurnProcessor.ProcessAsync: {context.GroupTurn.MemberName} passed");
                        context.GroupTurn.Passed = true;
                        context.Messages.Add(ConversationMessageFactory.CreateToolMessage(toolCall, new ToolResult { Title = "pass", Output = "Passed." }));
                        hooks.OnToolCallCompleted?.Invoke(toolCall, new ToolResult { Title = "pass", Output = "Passed." });
                        continue;
                    }

                    if (!Automaton.Core.Services.GroupChat.GroupChatToolPolicy.IsAllowed(context.GroupTurn, toolCall.Tool) ||
                        string.Equals(toolCall.Tool, Automaton.Core.Services.GroupChat.GroupChatToolPolicy.PassToolId, StringComparison.OrdinalIgnoreCase))
                    {
                        AutomatonDebug.LogWarning($"[GROUPCHAT] ConversationTurnProcessor.ProcessAsync: refused tool call {toolCall.Tool} on {context.GroupTurn.MemberName}'s chat turn");
                        var refusal = new InvalidOperationException(context.GroupTurn.MayPass || !string.Equals(toolCall.Tool, Automaton.Core.Services.GroupChat.GroupChatToolPolicy.PassToolId, StringComparison.OrdinalIgnoreCase)
                            ? Automaton.Core.Services.GroupChat.GroupChatToolPolicy.RefusalText
                            : "Operator asked you directly, so you cannot pass this turn. Reply in words.");
                        context.Messages.Add(ConversationMessageFactory.CreateToolErrorMessage(toolCall, refusal, "Error: " + refusal.Message));
                        hooks.OnToolCallFailed?.Invoke(toolCall, refusal);
                        continue;
                    }
                }

                try
                {
                    var tool = await _toolRegistry.GetToolAsync(toolCall.Tool).ConfigureAwait(false);
                    if (tool == null)
                    {
                        // Tool not found - add error message but continue processing
                        AutomatonDebug.LogError($"ConversationTurnProcessor.ProcessAsync: Tool not found - {toolCall.Tool}");
                        context.Messages.Add(ConversationMessageFactory.CreateToolErrorMessage(
                            toolCall,
                            new InvalidOperationException($"Tool not found: {toolCall.Tool}"),
                            hooks.CreateToolErrorContent?.Invoke(new InvalidOperationException($"Tool not found: {toolCall.Tool}")) ?? "Error: Tool not found"));
                        hooks.OnToolCallFailed?.Invoke(toolCall, new InvalidOperationException($"Tool not found: {toolCall.Tool}"));
                        continue;
                    }

                    context.CallId = toolCall.Id;
                    ToolResult result;
                    var progressCall = toolCall;
                    context.ProgressCallback = text => hooks.OnToolProgress?.Invoke(progressCall, text);
                    try
                    {
                        result = await tool.ExecuteAsync(toolCall.Arguments, context).ConfigureAwait(false);
                    }
                    finally
                    {
                        context.ProgressCallback = null;
                    }
                    var transformedResult = hooks.TransformToolResultForContext?.Invoke(result) ?? result;
                    context.Messages.Add(ConversationMessageFactory.CreateToolMessage(toolCall, transformedResult));
                    // Images come off the raw result: both ToolResultContextSanitizer
                    // and the UI's own transform clone the result without attachments,
                    // since until now nothing carried them into the conversation.
                    AppendToolImages(context, hooks, toolCall, result);
                    hooks.OnToolCallCompleted?.Invoke(toolCall, result);
                    AutomatonDebug.Log($"ConversationTurnProcessor.ProcessAsync: Tool completed - tool={toolCall.Tool}");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (ConversationTurnHaltException ex)
                {
                    // The tool let it through. Recorded the same way as one it swallowed.
                    halt.Record(ex, $"tool {toolCall.Tool}");
                    context.Messages.Add(ConversationMessageFactory.CreateToolErrorMessage(toolCall, ex, $"Not completed: {ex.Message}"));
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"ConversationTurnProcessor.ProcessAsync: Tool failed - tool={toolCall.Tool}, error={ex.Message}");
                    context.Messages.Add(ConversationMessageFactory.CreateToolErrorMessage(
                        toolCall,
                        ex,
                        hooks.CreateToolErrorContent?.Invoke(ex)));
                    hooks.OnToolCallFailed?.Invoke(toolCall, ex);
                }

                if (halt.Exception != null)
                {
                    StopForHuman(context, response.ToolCalls, callIndex + 1, halt);
                }
            }

            // Passing ends a member's chat turn: there is nothing more for it to say.
            if (context.GroupTurn?.Passed == true)
            {
                AutomatonDebug.Log($"[GROUPCHAT] ConversationTurnProcessor.ProcessAsync: Exit - {context.GroupTurn.MemberName}'s turn ended by pass at round trip {roundTrip}");
                return;
            }

            // Each call's image was added right after its own result. With two or more calls
            // in one message that splits the results, which providers reject outright.
            var movedImages = ToolImageMessages.KeepToolResultsTogether(context.Messages);
            if (movedImages > 0)
            {
                AutomatonDebug.Log($"ConversationTurnProcessor.ProcessAsync: RoundTrip={roundTrip} moved {movedImages} tool image message(s) after the tool results");
            }

            // Only reachable while the model is still making tool calls: a response with
            // none breaks out above. So hitting the ceiling here always means the work was
            // still in flight, never that the model had finished and gone quiet.
            if (roundTrip == budget - 1)
            {
                if (refills < hooks.MaxRoundTripBudgetRefills)
                {
                    refills++;
                    budget += hooks.MaxToolRoundTripsPerUserMessage;

                    AutomatonDebug.LogWarning(
                        $"ConversationTurnProcessor.ProcessAsync: round-trip budget of {hooks.MaxToolRoundTripsPerUserMessage} exhausted with tool calls still in flight; " +
                        $"refilling ({refills}/{hooks.MaxRoundTripBudgetRefills}), budget now {budget}");

                    hooks.OnTurnIncomplete?.Invoke(
                        $"Reached the round-trip limit ({hooks.MaxToolRoundTripsPerUserMessage}) with the task still running — carrying on automatically " +
                        $"({refills}/{hooks.MaxRoundTripBudgetRefills}).");
                }
                else
                {
                    AutomatonDebug.LogError(
                        $"ConversationTurnProcessor.ProcessAsync: stopping after {budget} round trips ({refills} refill(s)); the task is still unfinished");

                    hooks.OnTurnIncomplete?.Invoke(
                        $"Stopped after {budget} tool round trips for this message ({refills} automatic continuation(s)). " +
                        "The task is unfinished — send \"continue\" to carry on.");
                }
            }

            hooks.AfterAssistantResponse?.Invoke(response);
        }
    }

    // Runs the model call and, on a recoverable provider validation error
    // (e.g. MiniMax "tool call result does not follow tool call (2013)"),
    // feeds the failure back into the conversation and retries — the automated
    // equivalent of the user typing "continue" to re-anchor the message array.
    private async Task<AIResponse?> GenerateResponseWithRecoveryAsync(
        ToolContext context,
        Dictionary<string, JsonSchema> toolSchemas,
        ConversationTurnProcessorHooks hooks,
        CancellationToken cancellationToken)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        if (toolSchemas == null)
        {
            throw new ArgumentNullException(nameof(toolSchemas));
        }

        if (hooks == null)
        {
            throw new ArgumentNullException(nameof(hooks));
        }

        if (context.Messages == null)
        {
            throw new InvalidOperationException("Messages list is null.");
        }

        AutomatonDebug.Log($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: Entry - messageCount={context.Messages.Count}, recoveriesUsed={_toolOrderingRecoveryCount}");

        while (true)
        {
            // Track whether this attempt streamed any text. If it did, we must NOT
            // retry on a mid-stream failure, otherwise the retry's output would be
            // appended on top of the partial text and garble the message.
            var streamedAnyText = false;
            Action<string>? trackingDelta = hooks.OnTextDelta == null
                ? null
                : delta =>
                {
                    streamedAnyText = true;
                    hooks.OnTextDelta(delta);
                };

            try
            {
                // Run on background thread to avoid NetworkOnMainThreadException on Android
                // Safety net for any path that put an image among tool results: the whole
                // request is refused otherwise, and the chat cannot recover by itself.
                var repaired = ToolImageMessages.KeepToolResultsTogether(context.Messages);
                if (repaired > 0)
                {
                    AutomatonDebug.LogWarning($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: moved {repaired} tool image message(s) out from between tool results before sending");
                }

                var response = await Task.Run(() =>
                {
                    // Transient context (the goal digest) is attached to a copy for this one
                    // request and rebuilt for the next, so it follows every tool call within
                    // the turn. context.Messages is what gets saved, and never carries it.
                    var requestMessages = Automaton.Core.Services.RequestContext.RequestContextProviders.Apply(context, toolSchemas.Keys);
                    if (!ReferenceEquals(requestMessages, context.Messages))
                    {
                        AutomatonDebug.Log($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: transient context attached to this request only ({requestMessages.Count} message(s))");
                    }

                    if (hooks.GenerateResponseAsync != null)
                    {
                        return hooks.GenerateResponseAsync(requestMessages, toolSchemas, trackingDelta, cancellationToken)!;
                    }

                    return _aiProvider.GenerateResponseAsync(
                        requestMessages,
                        toolSchemas,
                        _llmConfig.Model,
                        temperature: _llmConfig.Temperature,
                        maxTokens: _effectiveMaxOutputTokens,
                        cancellationToken: cancellationToken,
                        textDeltaCallback: trackingDelta);
                }, cancellationToken).ConfigureAwait(false);

                // The model ran out of output budget mid-generation. If it produced
                // nothing usable — no visible text, no complete tool call — then
                // returning this response would end the turn silently and look to
                // the user like the assistant simply stopped. Nudge it to continue
                // more concisely and retry.
                //
                // A truncated response that DID carry usable output is returned as
                // is: the visible text has already been streamed to the UI, so a
                // retry would append a second attempt on top of it.
                if (ShouldRetryTruncatedResponse(response, streamedAnyText))
                {
                    if (_truncationRecoveryCount >= MaxTruncationRecoveries)
                    {
                        AutomatonDebug.LogError($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: Exhausted truncation recovery attempts ({_truncationRecoveryCount}/{MaxTruncationRecoveries}); returning the empty truncated response. The model is spending its entire max_tokens budget without producing output — raise llm.maxTokens or lower the model's reasoning effort.");
                        return response;
                    }

                    _truncationRecoveryCount++;
                    AutomatonDebug.LogWarning($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: Response truncated at the token limit with no usable output (attempt {_truncationRecoveryCount}/{MaxTruncationRecoveries}, reasoningChars={response.Reasoning?.Length ?? 0}), nudging the model to continue concisely and retrying.");

                    context.Messages.Add(new Message
                    {
                        Id = Guid.NewGuid().ToString(),
                        Role = "user",
                        Content = response.TruncatedToolCalls.Count > 0
                            ? BuildTruncatedToolCallNudge(response.TruncatedToolCalls, _effectiveMaxOutputTokens)
                            : BuildTruncationRecoveryNudge()
                    });

                    continue;
                }

                AutomatonDebug.Log($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: Exit - model call succeeded, finishReason={response?.FinishReason}, truncated={response?.Truncated}, toolCalls={response?.ToolCalls?.Count ?? 0}");
                return response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // A dropped or refused connection is retried every few seconds for as long as it
            // takes; the user's Stop is what ends it (the cancellation above, or the delay
            // below). It used to give up after ten tries, and never retried once text had
            // streamed - yet "the connection was forcibly closed" mid-reply is exactly the
            // failure seen in practice. A partial reply is discarded first, through the same
            // rejection path the other recoveries use, so the resend does not stack on top of it.
            catch (Exception ex) when (TransientErrorPolicy.IsTransientException(ex))
            {
                _transientRetryCount++;
                var delay = hooks.ProviderRetryDelay(_transientRetryCount);
                if (streamedAnyText)
                {
                    AutomatonDebug.LogWarning("ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: connection lost mid-reply; discarding the partial reply before resending");
                    hooks.OnAssistantResponseRejected?.Invoke(new AIResponse(), "The connection to the model dropped mid-reply; the partial reply was discarded and the request is being sent again.");
                }

                AutomatonDebug.LogWarning($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: Provider connection error (attempt {_transientRetryCount}, text streamed={streamedAnyText}), retrying in {delay.TotalSeconds:0.#}s until stopped. Error: {ex.GetType().Name}: {ex.Message}");
                hooks.OnProviderRetrying?.Invoke(_transientRetryCount, delay, ex);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            // The assembled prompt did not fit the provider's context window, so
            // the request was rejected before generating anything. This is not a
            // transient fault and retrying the same payload would fail forever —
            // but compacting the conversation makes it genuinely smaller, so the
            // resend can succeed.
            //
            // It happens even when the configured limits look correct, because
            // the local estimator only measures messages: the serialized tool
            // schemas go out with every request and are never counted, so the
            // real prompt is always larger than the figure compaction decides on.
            catch (Exception ex) when (IsContextOverflowError(ex))
            {
                TryParseContextOverflow(ex, out var promptTokens, out var contextSize);
                var estimatedBefore = CompressionSupport.EstimateTokens(context.Messages);
                var uncounted = promptTokens > 0 ? promptTokens - estimatedBefore : 0;

                AutomatonDebug.LogWarning($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: Provider rejected the request for exceeding its context window (promptTokens={promptTokens}, contextSize={contextSize}, localEstimate={estimatedBefore}, unaccounted={uncounted} — chiefly the serialized tool schemas, which the estimator does not measure).");
                hooks.OnContextOverflow?.Invoke(promptTokens, contextSize);

                if (hooks.ForceCompactAsync == null)
                {
                    AutomatonDebug.LogError("ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: No ForceCompactAsync hook supplied, so the conversation cannot be shrunk; rethrowing the context-overflow error.");
                    throw;
                }

                if (_contextOverflowRecoveryCount >= MaxContextOverflowRecoveries)
                {
                    AutomatonDebug.LogError($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: Exhausted context-overflow recoveries ({_contextOverflowRecoveryCount}/{MaxContextOverflowRecoveries}); the conversation still does not fit. Rethrowing.");
                    throw;
                }

                _contextOverflowRecoveryCount++;
                AutomatonDebug.LogWarning($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: Compacting and resending (attempt {_contextOverflowRecoveryCount}/{MaxContextOverflowRecoveries}).");

                var compacted = await hooks.ForceCompactAsync(context, cancellationToken).ConfigureAwait(false);
                var estimatedAfter = CompressionSupport.EstimateTokens(context.Messages);

                // Resending an identical payload would fail identically. If
                // compaction could not remove anything — everything left is the
                // pinned recent tail — then looping is pointless.
                if (!compacted || estimatedAfter >= estimatedBefore)
                {
                    AutomatonDebug.LogError($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: Compaction freed nothing (compacted={compacted}, before={estimatedBefore}, after={estimatedAfter}); the payload would be unchanged, so rethrowing rather than looping.");
                    throw;
                }

                AutomatonDebug.LogWarning($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: Compaction freed {estimatedBefore - estimatedAfter} estimated tokens ({estimatedBefore} -> {estimatedAfter}); resending.");
            }
            catch (Exception ex) when (IsRecoverableToolOrderingError(ex))
            {
                if (_toolOrderingRecoveryCount >= MaxToolOrderingRecoveries)
                {
                    AutomatonDebug.LogError($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: Exhausted recovery attempts ({_toolOrderingRecoveryCount}/{MaxToolOrderingRecoveries}) for tool-ordering error, rethrowing: {ex.Message}");
                    throw;
                }

                _toolOrderingRecoveryCount++;
                var nudge = BuildToolOrderingRecoveryNudge(ex.Message);
                AutomatonDebug.LogWarning($"ConversationTurnProcessor.GenerateResponseWithRecoveryAsync: Recoverable tool-ordering error (attempt {_toolOrderingRecoveryCount}/{MaxToolOrderingRecoveries}), feeding error back and retrying. Error: {ex.Message}");

                context.Messages.Add(new Message
                {
                    Id = Guid.NewGuid().ToString(),
                    Role = "user",
                    Content = nudge
                });
            }
        }
    }

    /// <summary>
    /// Decides whether a truncated response is worth retrying.
    ///
    /// Only a truncated response that produced <em>nothing usable</em> qualifies.
    /// This is the reasoning-heavy failure mode: the model spends its whole
    /// max_tokens budget inside its thinking block, gets cut off mid-thought, and
    /// returns empty visible text with no completed tool call — which the agent
    /// loop would otherwise read as a finished turn.
    /// </summary>
    private static bool ShouldRetryTruncatedResponse(AIResponse? response, bool streamedAnyText)
    {
        if (response == null)
        {
            return false;
        }

        if (!response.Truncated)
        {
            return false;
        }

        // Text already on screen cannot be un-streamed; a retry would double it up.
        if (streamedAnyText)
        {
            return false;
        }

        if (response.ToolCalls != null && response.ToolCalls.Count > 0)
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(response.Text);
    }

    /// <summary>
    /// Asks for the remainder of a reply that was cut off mid-flight.
    /// </summary>
    /// <remarks>
    /// The wording matters more than it looks. What the model already wrote has
    /// been delivered and will be joined directly onto whatever comes next, so a
    /// continuation that re-introduces itself, restates the plan, or restarts the
    /// code block produces a visibly broken splice - which is the usual failure of
    /// typing "continue" by hand.
    /// </remarks>
    private static string BuildAutoContinueNudge()
    {
        return "[SYSTEM] Your previous message stopped because it hit the output token limit, not because it was " +
               "finished. Continue from exactly where it stopped, in the same format and mid-structure if that is " +
               "where it ended. Do not repeat, summarise or re-introduce anything you have already written, and do " +
               "not start the response again: what you wrote has already been shown and the next part will be " +
               "joined directly onto it.";
    }

    /// <summary>
    /// What to say when the output limit cut a tool call off mid-arguments.
    ///
    /// "Continue from where you stopped" is wrong here: the call was dropped, nothing ran, and
    /// the model cannot resume half a JSON argument. Told only to continue, it made the same
    /// oversized call again - on 2 Oct 2026 a chat tried to write one large file three times
    /// running, used up its automatic continues and stopped with nothing written.
    /// </summary>
    public static string BuildTruncatedToolCallNudge(IReadOnlyList<string> toolNames, int? maxOutputTokens)
    {
        if (toolNames == null)
        {
            throw new ArgumentNullException(nameof(toolNames));
        }

        var tools = string.Join(", ", toolNames.Distinct(StringComparer.OrdinalIgnoreCase).Select(name => $"'{name}'"));
        return $"[SYSTEM] Your {tools} tool call did NOT run: its arguments were longer than the output token limit " +
               $"({(maxOutputTokens.HasValue ? $"{maxOutputTokens.Value} tokens" : "a fixed budget")} for the whole response, thinking included), so the call was cut off and " +
               "discarded. Nothing was written or changed. Making the same call again will fail the same way. " +
               "Do the work in smaller calls instead: for a large file, write only the first part now (a few hundred " +
               "lines at most), then add the rest section by section with further edit calls. Keep your thinking " +
               "short and make the first smaller call now.";
    }

    private static readonly Regex ToolCallAsTextRegex = new(
        @"<tool_call>|<function=[\w.-]+>|<\|tool_call\|>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether a response with no tool calls nevertheless contains one written out as text.
    ///
    /// On 3 Oct 2026 Qwen, served by Strata, wrote a complete edit call as
    /// "&lt;tool_call&gt;&lt;function=edit&gt;&lt;parameter=...&gt;" inside its thinking. The server parses calls from
    /// the answer, not the thinking, so the response came back as finish_reason "stop" with no
    /// call and no visible text, and the chat simply stopped.
    /// </summary>
    public static bool WroteToolCallAsText(AIResponse response)
    {
        if (response == null)
        {
            return false;
        }

        if (response.ToolCalls != null && response.ToolCalls.Count > 0)
        {
            return false;
        }

        // Only when there is no answer besides the thinking: a reply that talks about tool-call
        // markup, or quotes some, is a finished reply.
        var text = response.Text ?? string.Empty;
        var visible = ThinkBlockRegex.Replace(text, string.Empty);
        if (!string.IsNullOrWhiteSpace(visible))
        {
            return false;
        }

        return ToolCallAsTextRegex.IsMatch(response.Reasoning ?? string.Empty) ||
               ToolCallAsTextRegex.IsMatch(text);
    }

    private static readonly Regex ThinkBlockRegex = new(
        @"<think>.*?(</think>|$)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether a response is thinking with nothing after it: no tool call and no visible answer.
    /// A response with no thinking either is left to the caller - there is nothing to go on.
    /// </summary>
    public static bool ThoughtButDidNotAnswer(AIResponse response)
    {
        if (response == null)
        {
            return false;
        }

        if (response.ToolCalls != null && response.ToolCalls.Count > 0)
        {
            return false;
        }

        var text = response.Text ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(ThinkBlockRegex.Replace(text, string.Empty)))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(response.Reasoning) || text.Contains("<think>", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildThinkingOnlyNudge()
    {
        return "[SYSTEM] Your last response was thinking only: it gave no answer and made no tool call, so nothing " +
               "happened. If you were repeating yourself, stop - do not restate the plan. Decide the single next " +
               "step and make that tool call now, or, if the work is finished, say so in a short answer.";
    }

    private static string BuildToolCallAsTextNudge()
    {
        return "[SYSTEM] Your last response contained a tool call written out as text (inside your thinking), not an " +
               "actual tool call, so it did NOT run and nothing was changed. Finish thinking first, then make the " +
               "call as a real tool call - do not write <tool_call> or <function=...> markup yourself. Make that " +
               "call now.";
    }

    private static string BuildTruncationRecoveryNudge()
    {
        return "[SYSTEM] Your previous turn was cut off because it reached the output token limit before producing " +
               "any answer or tool call — the entire budget was spent on internal reasoning. This is a length limit, " +
               "not a mistake in your reasoning. Continue from where you left off and commit to an action now: keep " +
               "deliberation short, and emit your tool call or your answer early in the response rather than after " +
               "further extended analysis.";
    }

    /// <summary>
    /// Detects a provider rejecting a request because the assembled prompt does
    /// not fit its context window, and recovers the two numbers the server
    /// reports with it.
    ///
    /// llama.cpp returns HTTP 400 with a body like:
    /// <code>
    /// {"error":{"code":400,"message":"request (129195 tokens) exceeds the available
    ///  context size (128000 tokens), try increasing it",
    ///  "type":"exceed_context_size_error","n_prompt_tokens":129195,"n_ctx":128000}}
    /// </code>
    /// The provider surfaces that body verbatim inside the HttpRequestException
    /// message, so both the type discriminator and the counts are recoverable.
    /// The counts are worth having: they are the only measurement of the real
    /// prompt size, and the local estimator cannot see the serialized tool
    /// schemas at all, so it always reads low by that amount.
    /// </summary>
    private static bool IsContextOverflowError(Exception ex)
    {
        return TryParseContextOverflow(ex, out _, out _);
    }

    private static readonly Regex StrataContextOverflowRegex = new(
        @"prompt \((?<prompt>\d+) tokens\) \+ max tokens \((?<max>\d+)\) exceeds the context \((?<context>\d+)\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool TryParseContextOverflow(Exception ex, out int promptTokens, out int contextSize)
    {
        promptTokens = 0;
        contextSize = 0;

        if (ex == null)
        {
            return false;
        }

        for (var current = ex; current != null; current = current.InnerException)
        {
            var message = current.Message;
            if (string.IsNullOrEmpty(message))
            {
                continue;
            }

            // Strata says it differently, with no error type of its own and the counts only in
            // the sentence: "prompt (121087 tokens) + max tokens (10000) exceeds the context
            // (131072); requests are never truncated". Unrecognised, that was a plain failed
            // send on 3 Oct 2026 instead of a compact-and-resend.
            var strata = StrataContextOverflowRegex.Match(message);
            if (strata.Success)
            {
                int.TryParse(strata.Groups["prompt"].Value, out promptTokens);
                int.TryParse(strata.Groups["context"].Value, out contextSize);
                return true;
            }

            var matchesType = message.Contains("exceed_context_size_error", StringComparison.OrdinalIgnoreCase) ||
                              message.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase);
            var matchesText = message.Contains("exceeds the available context size", StringComparison.OrdinalIgnoreCase) ||
                              message.Contains("exceeds the context", StringComparison.OrdinalIgnoreCase) ||
                              message.Contains("maximum context length", StringComparison.OrdinalIgnoreCase);
            if (!matchesType && !matchesText)
            {
                continue;
            }

            // Best effort — the flag matters, the numbers are for reporting only.
            promptTokens = ExtractJsonInteger(message, "n_prompt_tokens");
            contextSize = ExtractJsonInteger(message, "n_ctx");
            return true;
        }

        return false;
    }

    private static int ExtractJsonInteger(string message, string propertyName)
    {
        if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(propertyName))
        {
            return 0;
        }

        var match = Regex.Match(message, "\"" + Regex.Escape(propertyName) + "\"\\s*:\\s*(\\d+)");
        if (!match.Success)
        {
            return 0;
        }

        return int.TryParse(match.Groups[1].Value, out var value) ? value : 0;
    }

    private static bool IsRecoverableToolOrderingError(Exception ex)
    {
        if (ex == null)
        {
            return false;
        }

        for (var current = ex; current != null; current = current.InnerException)
        {
            var message = current.Message;
            if (string.IsNullOrEmpty(message))
            {
                continue;
            }

            if (message.Contains("tool call result does not follow tool call", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("(2013)", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildToolOrderingRecoveryNudge(string providerError)
    {
        return "[SYSTEM] The previous request to the model was rejected because a tool result was not correctly paired with " +
               "its tool call (provider error: " + (providerError ?? "unknown") + "). This is a transient message-ordering problem, " +
               "not a mistake in your reasoning. Continue from the current state and re-issue any tool calls you still need.";
    }

    /// <summary>
    /// Ends the turn because a callback said only the human can go on. Every tool call of this
    /// message that has not run is answered first - a call left without a result makes the
    /// provider refuse the conversation's next request - and images are put after the results.
    /// </summary>
    private static void StopForHuman(ToolContext context, IReadOnlyList<ToolCallRequest> calls, int firstNotRun, TurnHalt halt)
    {
        var exception = halt.Exception!;
        var notRun = 0;
        for (var index = firstNotRun; index < calls.Count; index++)
        {
            context.Messages.Add(ConversationMessageFactory.CreateToolErrorMessage(
                calls[index],
                exception,
                $"Not run: the turn stopped for the human - {exception.Message}"));
            notRun++;
        }

        ToolImageMessages.KeepToolResultsTogether(context.Messages);
        AutomatonDebug.LogWarning($"ConversationTurnProcessor.StopForHuman: turn stopped at {halt.Where}; {notRun} later tool call(s) answered as not run - {exception.GetType().Name}: {exception.Message}");
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();
    }

    /// <summary>The first stop-for-the-human raised during a turn, and where.</summary>
    private sealed class TurnHalt
    {
        public ConversationTurnHaltException? Exception { get; private set; }
        public string Where { get; private set; } = string.Empty;

        public void Record(ConversationTurnHaltException exception, string where)
        {
            if (Exception != null)
            {
                return;
            }

            Exception = exception;
            Where = where;
            AutomatonDebug.LogWarning($"ConversationTurnProcessor: halt raised by {where} - {exception.Message}");
        }
    }

    /// <summary>
    /// The tools a request in this conversation offers the model, exactly as a turn sends
    /// them, and records them on <paramref name="context"/> so tools never name one this chat
    /// was not given. Public so a suggested-reply request (SUGGESTREPLY.md) can send the same
    /// list: the tools are part of the prompt prefix the provider caches.
    /// </summary>
    public async Task<Dictionary<string, JsonSchema>> BuildRequestToolSchemasAsync(
        ToolContext context,
        Func<ToolContext, Dictionary<string, JsonSchema>, Dictionary<string, JsonSchema>>? filterToolSchemas)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        AutomatonDebug.Log($"ConversationTurnProcessor.BuildRequestToolSchemasAsync: Entry - agent='{context.Agent}', filtered={filterToolSchemas != null}");
        var toolSchemas = await GetToolSchemasAsync().ConfigureAwait(false);
        if (filterToolSchemas != null)
        {
            toolSchemas = filterToolSchemas(context, toolSchemas) ?? toolSchemas;
            AutomatonDebug.Log($"ConversationTurnProcessor.BuildRequestToolSchemasAsync: Filtered tool schemas to {toolSchemas.Count}");
        }

        // report_outcome is how a Director worker says how its run ended. It means nothing in
        // any other conversation, so no other conversation is offered it.
        if (!string.Equals(context.Agent, Automaton.Core.Services.Goals.GoalTrackingService.WorkerAgent, StringComparison.OrdinalIgnoreCase) &&
            toolSchemas.Remove(Automaton.Core.Services.Goals.GoalTrackingService.ReportOutcomeToolId))
        {
            AutomatonDebug.Log($"ConversationTurnProcessor.BuildRequestToolSchemasAsync: report_outcome withheld from agent '{context.Agent}'");
        }

        // Background workers are for chats on a cloud model only: a local server is one slot, and
        // workers would queue behind each other on it. A worker never starts workers of its own.
        if (!Automaton.Core.Services.Workers.BackgroundWorkerInfo.IsOffered(context) &&
            toolSchemas.Remove(Automaton.Core.Services.Workers.BackgroundWorkerInfo.ToolId))
        {
            AutomatonDebug.Log($"ConversationTurnProcessor.BuildRequestToolSchemasAsync: {Automaton.Core.Services.Workers.BackgroundWorkerInfo.ToolId} withheld (cloud model={context.IsCloudModel}, worker chat={Automaton.Core.Services.Workers.BackgroundWorkerInfo.IsWorkerChat(context.ConversationStateId)})");
        }

        // A guest's turn is talk only (GUESTS.md): the model is offered nothing to call.
        if (context.Guest != null && toolSchemas.Count > 0)
        {
            AutomatonDebug.Log($"ConversationTurnProcessor.BuildRequestToolSchemasAsync: all {toolSchemas.Count} tool(s) withheld - guest '{context.Guest.GuestName}'s turn");
            toolSchemas = new Dictionary<string, JsonSchema>();
        }

        // A group chat member's chat turn is offered its read-only allowlist, plus pass when it
        // may decline (MULTICHAT.md §3.5). Everything else is withheld.
        if (context.GroupTurn != null)
        {
            var before = toolSchemas.Count;
            toolSchemas = toolSchemas
                .Where(entry => Automaton.Core.Services.GroupChat.GroupChatToolPolicy.IsAllowed(context.GroupTurn, entry.Key))
                .ToDictionary(entry => entry.Key, entry => entry.Value);
            if (context.GroupTurn.MayPass)
            {
                toolSchemas[Automaton.Core.Services.GroupChat.GroupChatToolPolicy.PassToolId] = new JsonSchema
                {
                    Type = "object",
                    Description = "Decline this turn in the group chat because you have nothing useful to add. Nothing is posted.",
                    Properties = new Dictionary<string, JsonSchemaProperty>(),
                    Required = new List<string>()
                };
            }

            AutomatonDebug.Log($"[GROUPCHAT] ConversationTurnProcessor.BuildRequestToolSchemasAsync: {context.GroupTurn.MemberName}'s chat turn offered {toolSchemas.Count} of {before} tool(s) (mayPass={context.GroupTurn.MayPass})");
        }

        // Tools consult this so their messages never name a tool this chat was not given.
        context.AvailableToolIds = toolSchemas.Keys.ToList();
        AutomatonDebug.Log($"ConversationTurnProcessor.BuildRequestToolSchemasAsync: Exit - {toolSchemas.Count} tool(s)");
        return toolSchemas;
    }

    private async Task<Dictionary<string, JsonSchema>> GetToolSchemasAsync()
    {
        var schemas = new Dictionary<string, JsonSchema>();
        var toolIds = await _toolRegistry.GetToolIdsAsync().ConfigureAwait(false);
        var shouldExposeSecondOpinion = _appConfig.Providers.Values.Count(provider => provider.Enabled) > 1;
        var liveConfig = LoadLiveConfig();

        // Songs need the local ACE-Step server; the tool is offered only once Music is turned on
        // (MUSIC.md §4), so a chat is never handed a tool that can only fail.
        var shouldExposeMusic = liveConfig.Music?.Enabled == true;

        // Images need stable-diffusion.cpp's sd-cli; offered only once turned on and sd-cli is there.
        var shouldExposeImages = Automaton.Core.Images.ImageGenerationService.IsOffered(liveConfig.Images);

        // Faces need the local face server; offered once "Offer to chats" is ticked on the Faces tab.
        var shouldExposeFaces = Automaton.Core.Faces.FaceDetectToolInfo.IsOffered(liveConfig.FaceDetect);
        var shouldExposeCamera = Automaton.Core.Faces.FaceDetectToolInfo.IsCameraOffered(liveConfig.FaceDetect);

        // The model's own computer; on unless switched off in Settings (XVPS.md).
        var shouldExposeVps = VpsToolInfo.IsOffered(liveConfig.Vps);
        AutomatonDebug.Log($"ConversationTurnProcessor.GetToolSchemasAsync: music={shouldExposeMusic}, images={shouldExposeImages}, faces={shouldExposeFaces}, camera={shouldExposeCamera}, vps={shouldExposeVps} (images enabled={liveConfig.Images?.Enabled == true}, live config={!ReferenceEquals(liveConfig, _appConfig)})");

        foreach (var toolId in toolIds)
        {
            if (toolId == "get_second_opinion" && !shouldExposeSecondOpinion)
            {
                continue;
            }

            if (MusicToolOutput.IsGatedTool(toolId) && !shouldExposeMusic)
            {
                continue;
            }

            if (Automaton.Core.Images.ImageToolOutput.IsGatedTool(toolId) && !shouldExposeImages)
            {
                continue;
            }

            if (Automaton.Core.Faces.FaceDetectToolInfo.IsGatedTool(toolId) && !shouldExposeFaces)
            {
                continue;
            }

            if (Automaton.Core.Faces.FaceDetectToolInfo.IsCameraTool(toolId) && !shouldExposeCamera)
            {
                continue;
            }

            if (VpsToolInfo.IsGatedTool(toolId) && !shouldExposeVps)
            {
                continue;
            }

            var tool = await _toolRegistry.GetToolAsync(toolId).ConfigureAwait(false);
            if (tool != null)
            {
                var schema = tool.Parameters;
                if (string.IsNullOrEmpty(schema.Description))
                {
                    schema.Description = tool.Description;
                }
                schemas[tool.Id] = schema;
            }
        }

        return schemas;
    }

    /// <summary>
    /// The config as it is now on disk, for the per-turn tool switches; the startup snapshot when
    /// there is no config service (tests, the Director) or it cannot be read.
    /// </summary>
    private AppConfig LoadLiveConfig()
    {
        if (_configService == null)
        {
            return _appConfig;
        }

        try
        {
            return _configService.LoadOrCreateConfig() ?? _appConfig;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ConversationTurnProcessor.LoadLiveConfig: could not read the config, using the startup copy - {ex.Message}");
            return _appConfig;
        }
    }

    private static bool IsUngroundedToolResponse(
        List<Message> messages,
        AIResponse response,
        Dictionary<string, JsonSchema> toolSchemas,
        int roundTrip)
    {
        if (toolSchemas.Count == 0)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] IsUngroundedToolResponse: FALSE - no tools");
            return false;
        }
        if (roundTrip > 0)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] IsUngroundedToolResponse: FALSE - roundTrip > 0");
            return false;
        }
        if (HasToolMessageSinceLatestUser(messages))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] IsUngroundedToolResponse: FALSE - has tool message since latest user");
            return false;
        }

        var latestUserMessage = messages
            .LastOrDefault(message => string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
            ?.Content ?? string.Empty;

        var userLikelyRequiredTool = UserLikelyRequiresToolPattern.IsMatch(latestUserMessage);
        var userContinuesPendingToolIntent = IsContinuationOfPendingToolIntent(messages);
        var assistantClaimsToolWork = AssistantClaimsToolWorkPattern.IsMatch(response.Text ?? string.Empty);

        // Both halves are required. What the request looks like is not evidence on its own:
        // a pasted log full of paths and words like "check", "build" and "run" matches
        // UserLikelyRequiresToolPattern every time, and reading a log the user has already
        // pasted needs no tool at all - so keying off the request alone threw away good
        // prose answers and, on the third strike, killed the turn.
        //
        // This guard is here to catch the model *claiming* work it never did. That claim is
        // in the response, so the response has to be part of the test. Previously
        // assistantClaimsToolWork was itself AND-ed with userLikelyRequiredTool and then
        // OR-ed back into the result, which reduces to the request check alone and made the
        // response text unable to affect the outcome at all.
        // A large paste is the grounding. When the user supplies the material in their own
        // message there is nothing for the model to have fetched, so an answer about that
        // material cannot be ungrounded no matter how tool-shaped the request looks - and
        // UserLikelyRequiresToolPattern matches a pasted log every single time, on the paths
        // and on words like "check", "run" and "build" that any log contains.
        var userSuppliedMaterial = UserSuppliedGroundingMaterial(latestUserMessage);

        var userWantsToolWork = userLikelyRequiredTool || userContinuesPendingToolIntent;
        var isUngrounded = userWantsToolWork && assistantClaimsToolWork && !userSuppliedMaterial;

        // The booleans come first and the message is truncated: this line used to lead with
        // the whole user message, so a large paste pushed the actual decision past the
        // syslog line limit and the reason was unreadable.
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
            $"[PROVIDERHTTPCHECK] IsUngroundedToolResponse: result={isUngrounded}, userLikelyRequiredTool={userLikelyRequiredTool}, userContinuesPending={userContinuesPendingToolIntent}, assistantClaims={assistantClaimsToolWork}, userSuppliedMaterial={userSuppliedMaterial}, responseLen={response.Text?.Length ?? 0}, userMsgLen={latestUserMessage.Length}, userMsg=[{Truncate(latestUserMessage, 200)}]");

        // The claim is what the guard acts on, so when one is found say what matched.
        // Without this a rejection names the booleans but never the words behind them,
        // and the pattern cannot be tuned from the syslog.
        if (assistantClaimsToolWork)
        {
            var claimMatch = AssistantClaimsToolWorkPattern.Match(response.Text ?? string.Empty);
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
                $"[PROVIDERHTTPCHECK] IsUngroundedToolResponse: claim matched '{claimMatch.Value}' at offset {claimMatch.Index}");
        }

        return isUngrounded;
    }

    /// <summary>
    /// Whether the user's message carries the material an answer would be grounded in -
    /// a pasted log, file or transcript rather than a bare instruction. Length alone is
    /// not enough (a long prose request is still a request), so this asks for bulk *and*
    /// the line structure that pasted output has and typed instructions do not.
    /// </summary>
    private static bool UserSuppliedGroundingMaterial(string userMessage)
    {
        if (string.IsNullOrWhiteSpace(userMessage))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, "[PROVIDERHTTPCHECK] UserSuppliedGroundingMaterial: FALSE - empty message");
            return false;
        }

        var lineCount = 1;
        foreach (var character in userMessage)
        {
            if (character == '\n')
            {
                lineCount++;
            }
        }

        // Tuned against the two real rejections of 29 Aug 2026 - a 2,924-character log and
        // a 91,114-character one - and kept clear of ordinary multi-line questions.
        const int minimumLength = 800;
        const int minimumLines = 10;

        var supplied = userMessage.Length >= minimumLength && lineCount >= minimumLines;

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
            $"[PROVIDERHTTPCHECK] UserSuppliedGroundingMaterial: {supplied} - length={userMessage.Length} (min {minimumLength}), lines={lineCount} (min {minimumLines})");

        return supplied;
    }

    /// <summary>Shortens text for a log line, so one paste cannot bury the rest of it.</summary>
    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.Length <= maxLength)
        {
            return value;
        }

        return string.Concat(value.AsSpan(0, maxLength), $"... [+{value.Length - maxLength} chars]");
    }

    private static bool HasToolMessageSinceLatestUser(List<Message> messages)
    {
        var latestUserIndex = messages.FindLastIndex(message =>
            string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase));

        if (latestUserIndex < 0)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] HasToolMessageSinceLatestUser: FALSE - no user message found");
            return false;
        }

        for (var i = latestUserIndex + 1; i < messages.Count; i++)
        {
            if (string.Equals(messages[i].Role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] HasToolMessageSinceLatestUser: TRUE - found tool message at index {i}");
                return true;
            }
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PROVIDERHTTPCHECK] HasToolMessageSinceLatestUser: FALSE - no tool message found after user index {latestUserIndex}");
        return false;
    }

    private static bool ShouldInjectPendingToolIntentNudge(
        List<Message> messages,
        Dictionary<string, JsonSchema> toolSchemas)
    {
        return toolSchemas.Count > 0 && IsContinuationOfPendingToolIntent(messages);
    }

    private static bool IsContinuationOfPendingToolIntent(List<Message> messages)
    {
        var latestUserIndex = messages.FindLastIndex(message =>
            string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase));

        if (latestUserIndex < 0 ||
            !UserContinuationPattern.IsMatch(messages[latestUserIndex].Content ?? string.Empty))
        {
            return false;
        }

        for (var i = latestUserIndex - 1; i >= 0; i--)
        {
            var message = messages[i];
            if (string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                return !HasToolParts(message) &&
                       AssistantPromisesToolWorkPattern.IsMatch(message.Content ?? string.Empty);
            }

            return false;
        }

        return false;
    }

    private static bool HasToolParts(Message message)
    {
        return message.Parts.Any(part =>
            string.Equals(part.Type, "tool", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(part.CallId));
    }

    private static string BuildUngroundedToolResponseNudge()
    {
        return "[SYSTEM] Your previous assistant response was rejected because the user request requires workspace/tool state, " +
               "but you returned ordinary assistant text without any tool call. Do not claim that you created, read, edited, ran, " +
               "or checked anything unless a tool call has actually returned that result. Call the appropriate tool now. " +
               "If no tool is needed, answer briefly without claiming external action.";
    }

    /// <summary>
    /// Follows a tool result with a synthetic user message carrying any images it
    /// produced, then prunes older ones.
    ///
    /// The image cannot ride on the tool result itself — see
    /// <see cref="ToolImageMessages"/>. Pruning happens here rather than at send
    /// time so the conversation that gets persisted is the same one the model saw.
    /// </summary>
    private static void AppendToolImages(
        ToolContext context,
        ConversationTurnProcessorHooks hooks,
        ToolCallRequest toolCall,
        ToolResult result)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        if (toolCall is null)
        {
            throw new ArgumentNullException(nameof(toolCall));
        }

        if (!ToolImageMessages.CarriesImages(result))
        {
            return;
        }

        AutomatonDebug.Log($"ConversationTurnProcessor.AppendToolImages: Entry - tool={toolCall.Tool}, callId={toolCall.Id}");

        var imageMessage = ToolImageMessages.Create(toolCall.Tool, toolCall.Id, result);
        if (imageMessage is null)
        {
            AutomatonDebug.LogWarning($"ConversationTurnProcessor.AppendToolImages: Exit - tool={toolCall.Tool} reported images but none could be converted");
            return;
        }

        context.Messages.Add(imageMessage);
        hooks.OnToolImageMessage?.Invoke(toolCall, imageMessage);

        var pruned = ToolImageMessages.Prune(context.Messages, hooks.RetainedToolImages);

        AutomatonDebug.Log($"ConversationTurnProcessor.AppendToolImages: Exit - tool={toolCall.Tool}, added {imageMessage.Attachments.Count} image(s), pruned {pruned} older message(s)");
    }

    private static string BuildPendingToolIntentNudge()
    {
        return "[SYSTEM] The previous assistant message promised to inspect, read, find, run, or modify workspace state, " +
               "but no tool call was recorded. The user's latest message is a continuation request. Continue by calling the appropriate tool now. " +
               "Do not describe that you will use a tool; actually emit the tool call.";
    }
}

public sealed class ConversationTurnProcessorHooks
{
    public int MaxToolRoundTripsPerUserMessage { get; set; } = 80;

    /// <summary>
    /// How many further budgets of <see cref="MaxToolRoundTripsPerUserMessage"/> a turn may
    /// earn when it runs out while the model is still making tool calls.
    ///
    /// The limit exists to stop a runaway, but running out mid-task is the ordinary case for
    /// a long job, and ending the turn there means the work stops until a human types
    /// "continue" — which reads as the model quitting for no reason. Refilling keeps it
    /// going; the loop detectors, not this ceiling, are what stop a model going in circles.
    /// Set to 0 to stop at the first limit.
    /// </summary>
    public int MaxRoundTripBudgetRefills { get; set; } = 12;

    /// <summary>
    /// Base wait before asking again when the provider returns nothing; multiplied by the
    /// attempt number, so 2s, 4s, 6s. Zero in tests, which should not sit out a real minute
    /// to prove the retry happened.
    /// </summary>
    public TimeSpan NullResponseRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Longest reply the model may generate, when the selected model carries its own cap.
    /// Null uses the global <c>Llm.MaxTokens</c>.
    /// </summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>
    /// Set by the processor, read by the host: make the remaining requests of this turn with
    /// thinking switched off.
    ///
    /// It is raised when a model has looped inside its reasoning channel until the nudges ran
    /// out, which is the one failure that taking the channel away reliably fixes. A host that
    /// cannot vary the setting may ignore it; the turn then fails as it did before, rather
    /// than looping indefinitely. Reset at the start of every turn.
    /// </summary>
    public bool SuppressThinking { get; set; }
    public bool EnforceToolUseGrounding { get; set; } = true;
    public Func<ToolContext, Dictionary<string, JsonSchema>, Dictionary<string, JsonSchema>>? FilterToolSchemas { get; set; }
    public Func<List<Message>, Dictionary<string, JsonSchema>, Action<string>?, CancellationToken, Task<AIResponse?>>? GenerateResponseAsync { get; set; }
    public Func<ToolContext, int, CancellationToken, Task>? BeforeRoundTripAsync { get; set; }
    public Func<string>? CreateAssistantMessageId { get; set; }
    public Action<string>? OnTextDelta { get; set; }
    public Action<AIResponse>? AfterAssistantResponse { get; set; }
    public Action<AIResponse, string>? OnAssistantResponseRejected { get; set; }

    /// <summary>
    /// Raised when a response was cut short mid-stream because the model was
    /// looping. The string is the human-readable diagnosis. Lets the UI surface
    /// "the model got stuck and was stopped" rather than silently showing a
    /// truncated think block.
    /// </summary>
    public Action<AIResponse, string>? OnStreamingLoopAborted { get; set; }
    public Action<ToolCallRequest>? OnToolCallStarting { get; set; }
    public Action<ToolCallRequest, ToolResult>? OnToolCallCompleted { get; set; }
    public Action<ToolCallRequest, Exception>? OnToolCallFailed { get; set; }

    /// <summary>
    /// A running tool reported progress through <see cref="ToolContext.ProgressCallback"/>:
    /// (the call, the line). For the status line only; nothing is added to the chat.
    /// </summary>
    public Action<ToolCallRequest, string>? OnToolProgress { get; set; }

    public Func<ToolResult, ToolResult>? TransformToolResultForContext { get; set; }

    /// <summary>
    /// Raised when a tool returned images and they were appended to the conversation
    /// as a synthetic user message. Lets the UI show the image inline — for a grid
    /// descent that is the whole point, since the operator wants to watch the model
    /// zoom in rather than infer it from tool arguments.
    /// </summary>
    public Action<ToolCallRequest, Message>? OnToolImageMessage { get; set; }

    /// <summary>
    /// How many tool-produced images stay in the conversation. Screenshots are large
    /// and a descent produces one per step, so old views are stubbed out rather than
    /// left to consume the context window.
    /// </summary>
    public int RetainedToolImages { get; set; } = ToolImageMessages.DefaultRetainedImages;
    public Func<Exception, string>? CreateToolErrorContent { get; set; }

    /// <summary>
    /// Raised when the turn ends without the model actually finishing — the
    /// round-trip budget ran out, or the provider handed back nothing. Both
    /// paths otherwise fall out of the loop in silence, which is what makes a
    /// long task look like it "just stopped for no reason".
    /// </summary>
    public Action<string>? OnTurnIncomplete { get; set; }

    /// <summary>
    /// The provider connection failed and the request will be sent again after the delay:
    /// (attempt, delay, error). Retries continue until the turn is cancelled.
    /// </summary>
    public Action<int, TimeSpan, Exception>? OnProviderRetrying { get; set; }

    /// <summary>The wait before provider retry number n. Replaceable so tests need not wait.</summary>
    public Func<int, TimeSpan> ProviderRetryDelay { get; set; } = TransientErrorPolicy.ComputeTurnRetryDelay;

    /// <summary>
    /// Compacts the conversation unconditionally and reports whether anything
    /// was actually removed. Called when the provider rejects a request for
    /// exceeding its context window, so the turn can shrink and resend rather
    /// than failing outright.
    ///
    /// Compaction lives with the caller because building the summary needs the
    /// AI provider and a surface to report progress on, neither of which this
    /// class owns. When the hook is not supplied, context-overflow errors are
    /// surfaced to the caller unchanged.
    /// </summary>
    public Func<ToolContext, CancellationToken, Task<bool>>? ForceCompactAsync { get; set; }

    /// <summary>
    /// Raised when a request was rejected for overflowing the provider's context
    /// window. Arguments are the provider-reported prompt token count and the
    /// provider's context size, so the UI can explain the shortfall concretely.
    /// </summary>
    public Action<int, int>? OnContextOverflow { get; set; }
}
