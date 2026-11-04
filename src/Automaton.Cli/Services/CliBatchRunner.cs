using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>Non-terminal execution using the shared processor and CLI recovery journal.</summary>
internal sealed class CliBatchRunner(IAIProvider provider, IToolRegistry registry, AppConfig config, string systemPrompt)
{
    internal async Task<CliRunResult> RunAsync(CliCommandLine options, string prompt,
        CliConversationPersistence persistence, ConversationState? saved, CliRunOutput output, CancellationToken cancellationToken)
        => (await RunCoreAsync(options, prompt, persistence, saved, output, cancellationToken).ConfigureAwait(false)) with { ReadOnly = options.ReadOnly };

    private async Task<CliRunResult> RunCoreAsync(CliCommandLine options, string prompt,
        CliConversationPersistence persistence, ConversationState? saved, CliRunOutput output, CancellationToken cancellationToken)
    {
        var runId = persistence.StateId;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.TimeoutSeconds));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token, output.BrokenPipeToken);
        CliRunResult? stopped = null;
        string? lastIncomplete = null;
        var completed = false;
        await using var budget = new CliExecutionBudget(new(options.MaxRequests, options.MaxToolCalls, options.MaxOutputCharacters, options.MaxTotalTokens), stop.Token)
        { ToolPolicy = GuardTool };
        using var execution = ExecutionBudgetScope.Enter(budget);
        var executionProvider = CliBudgetedProvider.Wrap(provider);
        var executionRegistry = new CliBudgetedRegistry(registry);
        var context = new ToolContext
        {
            SessionId = saved?.SessionId ?? Guid.NewGuid().ToString(), MessageId = Guid.NewGuid().ToString(), Agent = "chat",
            ConversationStateId = persistence.StateId,
            Directory = options.Cwd ?? saved?.Directory ?? Environment.CurrentDirectory,
            Worktree = saved?.Worktree ?? options.Cwd ?? Environment.CurrentDirectory,
            ProjectId = saved?.ProjectId, CancellationToken = budget.Token,
            Messages = saved?.Messages ?? [new Message { Id = Guid.NewGuid().ToString(), Role = "system", Content = systemPrompt }]
        };
        var location = CliConversationLocation.Resolve(Automaton.Core.Services.ConfigDatabase.Instance, saved, context.Directory);
        location.Apply(context);
        if (context.Messages.Count == 0)
            context.Messages.Add(new Message { Id = Guid.NewGuid().ToString(), Role = "system", Content = systemPrompt });
        CliPromptTemplates.Apply(context);
        ConversationState Snapshot()
        {
            var state = persistence.CreateState(context);
            state.SelectedProviderKey = config.Llm.Provider;
            state.SelectedModelId = config.Llm.Model;
            state.ReasoningEffort = options.Effort ?? saved?.ReasoningEffort;
            return state;
        }
        var checkpoint = new CliTurnCheckpoint(persistence, Snapshot);
        void Stop(string status, int code, string message, object? data = null)
        {
            if (Interlocked.CompareExchange(ref stopped, new(runId, status, code, Error: message), null) == null)
                output.Event(runId, status, data ?? new { message });
            stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
        }
        void GuardTool(string id, string args)
        {
            if (options.ReadOnly)
                try { CliReadOnlyPolicy.Check(id, args); }
                catch (CliReadOnlyViolationException ex) { Stop("permission-denied", 3, ex.Message, new { tool = id, readOnly = true }); }
            if (id != "question" && !options.AllowedTools.Contains(id)) Stop("permission-denied", 3, $"Tool '{id}' requires --allow-tool {id}.", new { tool = id });
            if (!CliToolCatalog.SupportsRun(id)) Stop("unavailable", 5, $"Tool '{id}' is unavailable in run mode. Use tools list --mode run for capabilities.");
            using var arguments = JsonDocument.Parse(args);
            if (arguments.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var property in arguments.RootElement.EnumerateObject())
            {
                if (id == "calendar_control" && property.Name.Equals("action", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String && property.Value.GetString()?.Trim().ToLowerInvariant() is "run_now" or "stop_run") Stop("unavailable", 5, "Calendar run controls require the persistent interactive scheduler host.");
                if (property.Name.Equals("background", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.True) Stop("unavailable", 5, "Background jobs require a persistent interactive host.");
                if (property.Name.Equals("deviceId", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.Value.GetString())) Stop("unavailable", 5, "Remote tool routing requires a connected interactive host.");
            }
        }
        context.AskQuestionCallback = request =>
        {
            Stop("input-required", 4, "This run needs a human answer. Resume it in an interactive chat.", request);
            return Task.FromResult(QuestionResponse.Unanswered());
        };
        context.AskPermissionCallback = request =>
        {
            stop.Token.ThrowIfCancellationRequested();
            // The tool-start gate grants only explicit exact tool ids. A tool's
            // own additional permission checks cannot silently open a dialog.
            return Task.CompletedTask;
        };
        context.AskPermissionWithCancellationCallback = (request, token) => { token.ThrowIfCancellationRequested(); return context.AskPermissionCallback(request); };
        context.AskQuestionWithCancellationCallback = (request, token) => { token.ThrowIfCancellationRequested(); return context.AskQuestionCallback(request); };
        context.UIMessageCallback = message => output.Event(runId, "progress", new { message = message.Content });
        IDisposable acquired;
        try { acquired = await persistence.BeginTurnAsync(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return cancellationToken.IsCancellationRequested
                ? new(runId, "cancelled", 130, Error: "Run cancelled before execution.")
                : new(runId, "timeout", 124, Error: "Execution timeout reached while waiting for the chat.");
        }
        using var lease = acquired;
        List<ChatAttachment> attachments;
        try
        {
            attachments = await CliAttachments.PrepareAsync(options.Attachments, context.Directory, stop.Token);
            if (options.ReadOnly) CliReadOnlyPolicy.CheckAttachments(attachments);
            CliAttachments.ValidateProvider(context.Messages.SelectMany(message => message.Attachments ?? []).Concat(attachments).ToList(),
                config.Providers.TryGetValue(config.Llm.Provider, out var selectedProvider) ? selectedProvider.Type : provider.Id);
            if (attachments.Any(item => item.Kind == ChatAttachmentKind.Staged) && !options.AllowedTools.Overlaps(new[] { "read", "shell" }))
                return new(runId, "unavailable", 5, Error: "A staged attachment needs a file-reading tool. Explicitly allow read or shell for this run.");
        }
        catch (CliReadOnlyViolationException ex) { return new(runId, "permission-denied", 3, Error: ex.Message); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        { return cancellationToken.IsCancellationRequested ? new(runId, "cancelled", 130, Error: "Attachment preparation cancelled.") : new(runId, "timeout", 124, Error: "Attachment preparation timed out."); }
        catch (ArgumentException ex) { return new(runId, "configuration-error", 2, Error: ex.Message); }
        catch (InvalidOperationException ex) { return new(runId, "unavailable", 5, Error: ex.Message); }
        catch (Exception ex) { return new(runId, "failed", 1, Error: ex.Message); }
        try
        {
            var content = AttachmentMaterializer.Materialize(attachments, prompt, context.Directory);
            if (attachments.Any(item => item.Error != null)) return new(runId, "failed", 1, Error: "An attachment could not be materialized. No model request was made.");
            stop.Token.ThrowIfCancellationRequested();
            context.Messages.Add(new Message { Id = context.MessageId, Role = "user", Content = content, Attachments = attachments });
            checkpoint.Boundary();
            if (attachments.Count != 0) output.Event(runId, "attachments", attachments.Select(item => new { item.Id, item.FileName, item.Kind, item.MediaType, item.ByteSize }));
            output.Event(runId, "run-start", new { cwd = context.Directory, provider = config.Llm.Provider, model = config.Llm.Model, readOnly = options.ReadOnly });
            var hooks = new ConversationTurnProcessorHooks
            {
                MaxToolRoundTripsPerUserMessage = options.MaxRequests,
                MaxRoundTripBudgetRefills = 0,
                MaxOutputTokens = config.Llm.MaxTokens,
                FilterToolSchemas = (_, schemas) => (options.ReadOnly ? CliReadOnlyPolicy.Schemas(schemas) : schemas).Where(item => CliToolCatalog.SupportsRun(item.Key) && (item.Key == "question" || options.AllowedTools.Contains(item.Key)))
                    .ToDictionary(item => item.Key, item => item.Value),
                CreateAssistantMessageId = () => checkpoint.AssistantId,
                GenerateResponseAsync = async (messages, schemas, delta, token) =>
                {
                    budget.Check();
                    checkpoint.BeginResponse();
                    var response = await executionProvider.GenerateResponseAsync(CliReadOnlyPolicy.RequestMessages(messages, options.ReadOnly), schemas, config.Llm.Model,
                        config.Llm.Temperature, config.Llm.MaxTokens, token, delta).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    budget.Check();
                    return response;
                },
                OnTextDelta = text =>
                {
                    checkpoint.Append(text);
                    output.Event(runId, "assistant-delta", new { text });
                },
                OnAssistantResponseRejected = (_, reason) =>
                {
                    checkpoint.RejectResponse();
                    output.Event(runId, "warning", new { message = reason, discardedPartial = true });
                },
                OnStreamingLoopAborted = (_, reason) => output.Event(runId, "warning", new { message = reason }),
                OnToolCallStarting = call =>
                {
                    GuardTool(call.Tool, call.Arguments);
                    checkpoint.ToolStarting(call.Id);
                    output.Event(runId, "tool-start", new { tool = call.Tool, callId = call.Id });
                },
                OnToolCallCompleted = (call, result) =>
                {
                    checkpoint.ToolFinished();
                    var success = !result.Metadata.TryGetValue("success", out var outcome)
                        || !(outcome is false || outcome is JsonElement { ValueKind: JsonValueKind.False });
                    output.Event(runId, "tool-end", new { tool = call.Tool, callId = call.Id, success });
                },
                OnToolCallFailed = (call, exception) =>
                {
                    checkpoint.ToolFinished();
                    if (budget.Failure != null) return;
                    Stop("failed", 1, $"Tool '{call.Tool}' failed: {exception.Message}");
                },
                AfterAssistantResponse = response =>
                {
                    checkpoint.ResponseFinished();
                    completed = response.ToolCalls.Count == 0 && !response.Truncated && !response.LoopAborted && !string.IsNullOrWhiteSpace(response.Text);
                },
                OnTurnIncomplete = reason =>
                {
                    lastIncomplete = reason;
                    output.Event(runId, "warning", new { message = reason });
                }
            };
            await new ConversationTurnProcessor(executionProvider, executionRegistry, config.Llm, config).ProcessAsync(context, hooks, budget.Token).ConfigureAwait(false);
            budget.Check();
            if (budget.HasOutstandingOperations) throw new InvalidOperationException("Managed operations were still running when the turn returned.");
        }
        catch (Exception) when (budget.Failure != null) { stopped = new(runId, "budget-exhausted", 6, Error: budget.Failure.Message); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            stopped ??= cancellationToken.IsCancellationRequested
                ? new(runId, "cancelled", 130, Error: "Run cancelled.")
                : output.BrokenPipeToken.IsCancellationRequested
                    ? new(runId, "failed", 1, Error: "The output pipe was closed.")
                    : new(runId, "timeout", 124, Error: "Execution timeout reached.");
        }
        catch (Exception ex) { stopped ??= new(runId, "failed", 1, Error: ex.Message); }
        try { await budget.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { stopped = new(runId, "failed", 1, Error: "Execution cleanup failed: " + ex.Message); }
        try
        {
            checkpoint.Finish(context.Messages);
            if (!await persistence.SaveStateAsync(Snapshot())) throw new IOException("Conversation save failed; recovery checkpoint retained.");
        }
        catch (Exception ex) { stopped = new(runId, "failed", 1, Error: $"Work could not be saved: {ex.Message}"); }
        var answer = context.Messages.LastOrDefault(message => message.Role == "assistant")?.Content ?? string.Empty;
        if (stopped != null) return stopped with { Answer = answer, Usage = budget.Usage };
        if (!completed) return new(runId, budget.Usage.Requests >= options.MaxRequests ? "budget-exhausted" : "incomplete",
            budget.Usage.Requests >= options.MaxRequests ? 6 : 1, answer, lastIncomplete ?? "The turn ended without a complete answer.", budget.Usage);
        return new(runId, "completed", 0, answer, Usage: budget.Usage);
    }
}
