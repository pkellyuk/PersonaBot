using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal static class CliWorkerToolPolicy
{
    private static readonly HashSet<string> OwnerControls = new(["background_worker", "start_automaton", "stop_automaton", "manage_chats"], StringComparer.OrdinalIgnoreCase);
    internal static bool Allows(string id) => !OwnerControls.Contains(id) &&
        !id.StartsWith("ui_", StringComparison.OrdinalIgnoreCase) && !id.StartsWith("webview_", StringComparison.OrdinalIgnoreCase);
    internal static void Check(string id, string arguments)
    { if (!Allows(id)) throw new InvalidOperationException($"Tool '{id}' is unavailable in a background worker; its owner must use that control."); }
}

/// <summary>Runs the already-saved brief once, with no mutable foreground provider or transcript.</summary>
internal sealed class CliWorkerExecutor(IProviderFactory providers, IToolRegistry tools,
    Func<CliWorkerRun, PermissionRequest, CancellationToken, Task> permission,
    Func<CliWorkerRun, QuestionRequest, CancellationToken, Task<QuestionResponse>> question)
{
    internal async Task SeedAsync(CliWorkerRun run, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var persistence = new CliConversationPersistence(run.StateId, run.Owner.ProjectId);
        if (await persistence.LoadStateAsync() != null) throw new InvalidOperationException("The new worker chat already exists.");
        using var lease = await persistence.BeginTurnAsync(token); token.ThrowIfCancellationRequested();
        if (!await persistence.SaveStateAsync(run.Seed)) throw new IOException("The worker brief could not be saved.");
    }

    internal async Task<string?> ExecuteAsync(CliWorkerRun run, Action<string> progress, CancellationToken token)
    {
        var config = run.Configuration ?? throw new InvalidOperationException("The worker has no captured model configuration.");
        var selected = CliModelSelection.Resolve(config, run.Seed.SelectedProviderKey, run.Seed.SelectedModelId, run.Seed.ReasoningEffort, strict: true);
        if (!selected.Provider.IsCloud) throw new InvalidOperationException("Background workers require a captured cloud-model selection.");
        config = CliConfigurationEdit.Clone(config);
        config.Llm.Provider = selected.ProviderKey; config.Llm.Model = selected.ModelId; config.Llm.MaxTokens = selected.OutputTokens;
        var persistence = new CliConversationPersistence(run.StateId, run.Owner.ProjectId);
        var saved = await persistence.LoadStateAsync() ?? throw new IOException("The saved worker brief is missing.");
        if (saved.SelectedProviderKey != run.Seed.SelectedProviderKey || saved.SelectedModelId != run.Seed.SelectedModelId ||
            saved.Directory != run.Seed.Directory || saved.Worktree != run.Seed.Worktree || saved.ProjectId != run.Owner.ProjectId ||
            saved.FullPermissionMode != run.Seed.FullPermissionMode || saved.ReasoningEffort != run.Seed.ReasoningEffort)
            throw new InvalidOperationException("The worker's captured scope was changed before execution.");
        var context = new ToolContext
        {
            SessionId = saved.SessionId, MessageId = Guid.NewGuid().ToString(), Agent = "background-worker", ConversationStateId = run.StateId,
            Directory = saved.Directory, Worktree = saved.Worktree, ProjectId = saved.ProjectId, IsCloudModel = true,
            Messages = saved.Messages, CancellationToken = token, UIMessageCallback = message => progress(message.Content)
        };
        context.AskPermissionWithCancellationCallback = (request, cancellation) => permission(run, request, cancellation);
        context.AskPermissionCallback = request => permission(run, request, context.CancellationToken);
        var needsAnswer = false;
        context.AskQuestionWithCancellationCallback = async (request, cancellation) =>
        {
            var response = await question(run, request, cancellation).ConfigureAwait(false);
            if (response.TimedOut) needsAnswer = true;
            return response;
        };
        context.AskQuestionCallback = request => context.AskQuestionWithCancellationCallback(request, context.CancellationToken);
        return await CliBackgroundTurnEngine.RunAsync(persistence, context, config, selected, providers, tools,
            run.Seed.CompressionSettings, progress, token, CliWorkerToolPolicy.Check,
            schemas => schemas.Where(item => CliWorkerToolPolicy.Allows(item.Key)).ToDictionary(item => item.Key, item => item.Value),
            () => Task.FromResult(true), null, null, () => needsAnswer).ConfigureAwait(false);
    }
}
