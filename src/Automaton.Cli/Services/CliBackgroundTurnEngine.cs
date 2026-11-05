using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>Managed execution/checkpoint boundary shared by workers and inactive-parent continuations.</summary>
internal static class CliBackgroundTurnEngine
{
    internal static async Task<string?> RunAsync(CliConversationPersistence persistence, ToolContext context,
        Automaton.Core.Models.AppConfig config, CliModelSelection selected, IProviderFactory providers, IToolRegistry tools,
        ConversationCompressionSettings? compression, Action<string> progress, CancellationToken token,
        Action<string, string> toolPolicy, Func<Dictionary<string, JsonSchema>, Dictionary<string, JsonSchema>> filter,
        Func<Task<bool>> begin, Func<bool, Task>? finished, Func<IDisposable?>? bind, Func<bool> needsAnswer)
    {
        await using var budget = new CliExecutionBudget(CliExecutionLimits.Interactive, token) { ToolPolicy = toolPolicy };
        using var scope = ExecutionBudgetScope.Enter(budget);
        using var lease = await persistence.BeginTurnAsync(budget.Token).ConfigureAwait(false);
        context.CancellationToken = budget.Token;
        var provider = CliBudgetedProvider.Wrap(providers.CreateProvider(selected.ProviderKey, ReasoningEffortSettings.ApplyTo(selected.Provider, selected.Effort)));
        var registry = new CliBudgetedRegistry(tools);
        var checkpoint = new CliTurnCheckpoint(persistence, () => Snapshot());
        var settings = compression ?? new ConversationCompressionSettings { ContextLimitTokens = selected.ContextTokens,
            RecentMessagesToKeep = config.Llm.RecentMessagesToKeep, SummaryMaxCharacters = config.Llm.SummaryMaxCharacters };
        var started = false; var completed = false; IDisposable? binding = null;
        Automaton.Core.Models.ConversationState Snapshot()
        {
            var state = persistence.CreateState(context); state.SelectedProviderKey = selected.ProviderKey;
            state.SelectedModelId = selected.ModelId; state.ReasoningEffort = selected.Effort; return state;
        }
        async Task<CompressionOperationResult> Compact(bool force, CancellationToken cancellation)
        {
            return await CliContextCompactor.CompactAsync(context, settings, false, force, async (messages, limits, _, _, ct) =>
            {
                progress("Compacting background context");
                var summarizer = CliBudgetedProvider.Wrap(providers.CreateProvider(selected.ProviderKey, ReasoningEffortSettings.ApplyTo(selected.Provider, ReasoningEffortSettings.None)));
                var result = await summarizer.GenerateResponseAsync([
                    new() { Role = "system", Content = "Summarize older assistant context as concise factual working memory. Preserve paths, decisions, results and remaining work. Output only the summary." },
                    new() { Role = "user", Content = JsonSerializer.Serialize(messages) }], [], selected.ModelId, 0.1, selected.OutputTokens, ct).ConfigureAwait(false);
                return CompressionSupport.Truncate(result.Text, limits.SummaryMaxCharacters);
            }, cancellation).ConfigureAwait(false);
        }
        ConversationTurnProcessorHooks hooks = null!;
        hooks = new()
        {
            MaxToolRoundTripsPerUserMessage = 80, MaxRoundTripBudgetRefills = 0, MaxOutputTokens = selected.OutputTokens,
            FilterToolSchemas = (_, schemas) => filter(schemas), CreateAssistantMessageId = () => checkpoint.AssistantId,
            OnTextDelta = checkpoint.Append,
            GenerateResponseAsync = async (messages, schemas, delta, cancellation) =>
            {
                checkpoint.BeginResponse(); progress("Background model running");
                var effective = hooks.SuppressThinking ? CliBudgetedProvider.Wrap(providers.CreateProvider(selected.ProviderKey,
                    ReasoningEffortSettings.ApplyTo(selected.Provider, ReasoningEffortSettings.None))) : provider;
                return await effective.GenerateResponseAsync(messages, schemas, selected.ModelId, config.Llm.Temperature,
                    selected.OutputTokens, cancellation, delta).ConfigureAwait(false);
            },
            BeforeRoundTripAsync = async (_, _, cancellation) => { await Compact(false, cancellation).ConfigureAwait(false); },
            ForceCompactAsync = async (_, cancellation) => (await Compact(true, cancellation).ConfigureAwait(false)).Applied,
            AfterAssistantResponse = _ => checkpoint.ResponseFinished(), OnAssistantResponseRejected = (_, _) => checkpoint.RejectResponse(),
            OnStreamingLoopAborted = (_, _) => checkpoint.RejectResponse(),
            OnToolCallStarting = call => { checkpoint.ToolStarting(call.Id); progress("Tool: " + call.Tool); },
            OnToolCallCompleted = (_, _) => checkpoint.ToolFinished(), OnToolCallFailed = (_, _) => checkpoint.ToolFinished(),
            OnToolProgress = (_, message) => progress(message), OnTurnIncomplete = reason => throw new InvalidOperationException(reason)
        };
        try
        {
            if (!await begin().ConfigureAwait(false)) return null;
            started = true; binding = bind?.Invoke(); checkpoint.Boundary();
            await new ConversationTurnProcessor(provider, registry, config.Llm, config).ProcessAsync(context, hooks, budget.Token).ConfigureAwait(false);
            budget.Check();
            if (budget.HasOutstandingOperations) throw new InvalidOperationException("Background managed operations are still running.");
            if (needsAnswer()) throw new InvalidOperationException("The background turn needs a human answer. Review its saved chat before continuing.");
            completed = true;
            return context.Messages.LastOrDefault(message => message.Role == "assistant" && !string.IsNullOrWhiteSpace(message.Content))?.Content;
        }
        catch (Exception) when (budget.Failure != null) { throw budget.Failure; }
        finally
        {
            try { await budget.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                try
                {
                    if (started)
                    {
                        var saved = false;
                        try { checkpoint.Finish(context.Messages); saved = await persistence.SaveStateAsync(Snapshot()).ConfigureAwait(false); if (!saved) throw new IOException("Background work could not be saved; its recovery journal was preserved."); }
                        finally { if (finished != null) await finished(completed && saved).ConfigureAwait(false); }
                    }
                }
                finally { binding?.Dispose(); }
            }
        }
    }
}
