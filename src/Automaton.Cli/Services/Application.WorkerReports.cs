using Automaton.Cli.Pages;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.AI.Interfaces;
using Automaton.Cli.Shell;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.Cli.Services;

public partial class Application
{
    private readonly CliWorkerReports _workerReports;
    private readonly CliConversationActivity _conversationActivity = new();
    private CliInactiveReportPump? _inactiveReports;
    private CancellationTokenSource? _pendingChatOpening;

    internal Task QueueWorkerReportAsync(ChatPage chat, CliWorkerReport report, CancellationToken token)
    {
        _workerReports.Enqueue(report, token);
        _inactiveReports?.Wake();
        chat.WakeInputLoop();
        return Task.CompletedTask;
    }

    internal CliWorkerReport? PeekWorkerReport(ToolContext context)
    {
        if (_activeRemoteConversation != null || _activeRemoteSession != null || _persistenceService == null ||
            !string.Equals(context.ConversationStateId, _persistenceService.StateId, StringComparison.OrdinalIgnoreCase)) return null;
        return _workerReports.Peek(new(_persistenceService.StateId, context.ProjectId));
    }

    internal CliWorkerReportClaim? BeginWorkerReport(ChatPage chat, ToolContext context, CliWorkerReport report)
    {
        var persistence = _persistenceService;
        if (persistence == null || _activeRemoteConversation != null || _activeRemoteSession != null ||
            !new CliWorkerOwner(persistence.StateId, context.ProjectId).Matches(report.Owner) ||
            !new CliWorkerOwner(context.ConversationStateId ?? "", context.ProjectId).Matches(report.Owner))
            throw new InvalidOperationException("The worker report still belongs to its original parent. Reopen that local chat to receive it.");
        Message? message = null;
        var claim = _workerReports.TryClaim(report.Owner, report.Id, captured =>
        {
            message = new() { Id = "cli-worker-report-" + captured.Id, Role = "user", Content = CliWorkerReports.Format(captured) };
            var candidate = CreateConversationState(context);
            candidate.Messages = [.. context.Messages, message];
            // Checkpoint and Processing receipt commit in one SQLite transaction.
            // Loaded/UI state changes only after that transaction succeeds.
            persistence.Checkpoint(candidate);
        });
        if (claim != null)
        {
            context.Messages.Add(message!);
            chat.AddToolMessage(message!.Content);
        }
        return claim;
    }

    internal void FinishWorkerReport(CliWorkerReportClaim claim, bool completed) => _workerReports.Finish(claim, completed);

    internal void ConfigureInactiveReports(AppShell shell, ToolContext loaded, IToolRegistry tools,
        IProviderFactory? providers = null, Func<AppConfig>? configuration = null, bool automatic = true)
    {
        if (_inactiveReports != null) throw new InvalidOperationException("Inactive report processing is already configured.");
        _conversationActivity.SetLoaded(_activeRemoteConversation == null && _activeRemoteSession == null ? loaded.ConversationStateId ?? _persistenceService?.StateId : null);
        var executor = new CliInactiveReportExecutor(_workerReports, configuration ?? (() => _configService.LoadOrCreateConfig()),
            providers ?? _serviceProvider.GetRequiredService<IProviderFactory>(), tools, _hostedWorkerBindings.Bind,
            async (report, full, request, token) =>
            {
                var detail = request.Permission + (request.Patterns.Count == 0 ? "" : "\n" + string.Join("\n", request.Patterns));
                if (detail.Length > 32768) throw new UnauthorizedAccessException("The report permission request exceeds the terminal allowance.");
                if (!await shell.Chat.RequestReportPermissionAsync(detail, report.Owner.StateId, full,
                    () => _inactiveReports?.Stop(new(report.Id, report.Owner, "", "")), token).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("The background report permission was denied.");
            }, async (report, request, token) =>
            {
                token.ThrowIfCancellationRequested();
                await _serviceProvider.GetRequiredService<InboxService>().AddAsync(new InboxItem { SourceSessionId = report.Owner.StateId,
                    SourceTaskId = report.Id, Title = "Background parent needs input", Message = request.Question[..Math.Min(32768, request.Question.Length)] }).ConfigureAwait(false);
                return QuestionResponse.Unanswered();
            });
        _inactiveReports = new(_workerReports, _conversationActivity, _hostedWork,
            (report, progress, name, token) => executor.ExecuteAsync(report, progress, token, name), _shutdown.Token, automatic);
        shell.BackgroundReportTurns = () => _inactiveReports.Active;
        shell.StopBackgroundReport = target => shell.Chat.SetTransientStatus(_inactiveReports.Stop(target) ? "Stopping background report turn…" : "The report turn has already finished.");
        shell.ChatOpeningCancellation = () =>
        {
            var opening = Volatile.Read(ref _pendingChatOpening);
            return opening == null ? null : () => { try { opening.Cancel(); } catch (ObjectDisposedException) { } };
        };
        if (automatic) _inactiveReports.Wake();
    }

    private async Task<IAIProvider> OpenLocalWithReportOwnershipAsync(ChatPage chat, ToolContext context, CliChat target,
        Func<Task<CliLocalConversationActivation>> prepare)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, context.CancellationToken);
        Interlocked.Exchange(ref _pendingChatOpening, cancellation);
        try
        {
            using var opening = await _conversationActivity.BeginOpeningAsync(target.StateId, cancellation.Token).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            var activation = await prepare().ConfigureAwait(false); cancellation.Token.ThrowIfCancellationRequested();
            return await ActivateLocalChatAsync(chat, context, activation, target).ConfigureAwait(false);
        }
        finally { Interlocked.CompareExchange(ref _pendingChatOpening, null, cancellation); }
    }
}
