using Automaton.Cli.Pages;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Workers;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.Cli.Services;

public partial class Application
{
    private CliWorkers? _workers;
    private ToolContext? _workerForegroundContext;
    private ChatPage? _workerChat;
    private bool _workerStartBlockedForStoppedReport;
    private readonly CliHostedWorkerBindings _hostedWorkerBindings = new();

    internal void ConfigureWorkers(ChatPage chat, ToolContext context, IToolRegistry tools, IProviderFactory? providers = null)
    {
        if (_workers != null) throw new InvalidOperationException("CLI workers are already configured.");
        _workerForegroundContext = context; _workerChat = chat;
        var executor = new CliWorkerExecutor(providers ?? _serviceProvider.GetRequiredService<IProviderFactory>(), tools,
            async (run, request, token) =>
            {
                var detail = request.Permission + (request.Patterns.Count == 0 ? "" : "\n" + string.Join("\n", request.Patterns));
                if (detail.Length > 32768) throw new UnauthorizedAccessException("The worker permission request exceeds the terminal prompt allowance.");
                if (!await chat.RequestWorkerPermissionAsync(detail, run.Title, run.Owner.StateId, run.Seed.FullPermissionMode,
                    () => _workers!.Stop(run.Owner, run.Id), token).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("The worker permission request was denied.");
            }, async (run, request, token) =>
            {
                token.ThrowIfCancellationRequested();
                await _serviceProvider.GetRequiredService<InboxService>().AddAsync(new InboxItem
                {
                    SourceSessionId = run.StateId, SourceTaskId = run.Id, Title = "Worker needs input: " + run.Title,
                    Message = "Parent: " + run.Owner.StateId + "\n" + request.Question[..Math.Min(request.Question.Length, 32768)] +
                        "\nReview the saved worker chat and continue from its parent. No answer was assumed."
                }).ConfigureAwait(false);
                return QuestionResponse.Unanswered();
            });
        _workers = new(_hostedWork, _shutdown.Token, executor.SeedAsync, executor.ExecuteAsync,
            (report, token) => QueueWorkerReportAsync(chat, report, token), new CliWorkerStore(ConfigDatabase.Instance));
    }

    internal CliWorkerOwner WorkerOwner(ToolContext context)
    {
        if (_workers != null && _hostedWorkerBindings.TryGet(context, out var hosted)) return hosted.Owner;
        if (_workers == null || _workerForegroundContext == null || _persistenceService == null || _activeRemoteConversation != null || _activeRemoteSession != null ||
            !ReferenceEquals(context.Messages, _workerForegroundContext.Messages) || context.SessionId != _workerForegroundContext.SessionId ||
            !new CliWorkerOwner(_persistenceService.StateId, _workerForegroundContext.ProjectId).Matches(new(context.ConversationStateId ?? "", context.ProjectId)) ||
            BackgroundWorkerInfo.IsWorkerChat(context.ConversationStateId))
            throw new InvalidOperationException("Workers require the loaded local parent or an active bound hosted turn.");
        return new(_persistenceService.StateId, context.ProjectId);
    }

    internal void ConfigureWorkerPage(AppShell shell)
    {
        shell.Workers.Configure(() =>
        {
            if (_workerForegroundContext == null) return null;
            try { return new(WorkerOwner(_workerForegroundContext), _currentThreadLabel); }
            catch (InvalidOperationException) { return null; }
        }, _workers ?? throw new InvalidOperationException("CLI workers are not configured."), _workerReports,
            state => shell.ShowLocalHistory(new(state), "workers", readOnly: true), shell.Chat.WakeInputLoop);
    }

    internal CliWorkerParent CaptureWorkerParent(ToolContext context)
    {
        var owner = WorkerOwner(context);
        if (_hostedWorkerBindings.TryGet(context, out var hosted))
        {
            if (!hosted.WorkerStartAllowed) throw new InvalidOperationException("A stopped-worker report cannot start replacement workers. Wait for a human request.");
            return hosted;
        }
        if (_workerStartBlockedForStoppedReport) throw new InvalidOperationException("A stopped-worker report cannot start replacement workers. Wait for a human request.");
        var config = CliConfigurationEdit.Clone(_appConfig);
        var selected = CliModelSelection.Resolve(config, _llmConfig.Provider, _llmConfig.Model, _reasoningEffort, strict: true);
        var instructions = string.Join("\n\n", context.Messages.Where(message => message.Role == "system")
            .Select(message => CompressionSupport.StripSummary(message.Content)).Where(value => !string.IsNullOrWhiteSpace(value)));
        return new(owner, _currentThreadLabel, context.Directory, context.Worktree, selected.ProviderKey, selected.ModelId, selected.Effort,
            _workerChat!.FullPermissionMode, selected.Provider.IsCloud, instructions,
            new() { ContextLimitTokens = ActiveCompressionSettings.ContextLimitTokens, RecentMessagesToKeep = ActiveCompressionSettings.RecentMessagesToKeep,
                SummaryMaxCharacters = ActiveCompressionSettings.SummaryMaxCharacters }) { Configuration = config };
    }

    internal static Dictionary<string, JsonSchema> WithoutHostedWorkerSchema(ToolContext context, Dictionary<string, JsonSchema> schemas)
        => schemas.Where(item => item.Key != BackgroundWorkerInfo.ToolId).ToDictionary(item => item.Key, item => item.Value);

    internal Dictionary<string, JsonSchema> HostedWorkerSchemas(ToolContext context, Dictionary<string, JsonSchema> schemas)
        => _workers != null && _hostedWorkerBindings.TryGet(context, out _)
            ? schemas : WithoutHostedWorkerSchema(context, schemas);

    internal IDisposable? BindHostedWorkerTurn(ToolContext context, HostedConversationTurnBinding binding)
    {
        if (_workers == null || !context.IsCloudModel || string.IsNullOrWhiteSpace(context.ConversationStateId) ||
            BackgroundWorkerInfo.IsWorkerChat(context.ConversationStateId)) return null;
        var config = CliConfigurationEdit.Clone(binding.Configuration);
        config.Llm = CliConfigurationEdit.Clone(binding.RuntimeSettings);
        config.Providers[binding.ProviderKey] = CliConfigurationEdit.Clone(binding.Provider);
        var parent = new CliWorkerParent(new(context.ConversationStateId, context.ProjectId), binding.DisplayName,
            context.Directory, context.Worktree, binding.ProviderKey, binding.ModelId, binding.ReasoningEffort,
            binding.FullPermissionMode, binding.Provider.IsCloud,
            string.Join("\n\n", context.Messages.Where(message => message.Role == "system").Select(message => CompressionSupport.StripSummary(message.Content))),
            new() { ContextLimitTokens = binding.Compression.ContextLimitTokens, RecentMessagesToKeep = binding.Compression.RecentMessagesToKeep,
                SummaryMaxCharacters = binding.Compression.SummaryMaxCharacters }) { Configuration = config };
        return _hostedWorkerBindings.Bind(context, parent);
    }
}
