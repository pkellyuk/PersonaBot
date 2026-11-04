using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

internal sealed class CliInactiveReportExecutor(CliWorkerReports reports, Func<Automaton.Core.Models.AppConfig> configuration,
    IProviderFactory providers, IToolRegistry tools, Func<ToolContext, CliWorkerParent, IDisposable?> bind,
    Func<CliWorkerReport, bool, PermissionRequest, CancellationToken, Task> permission,
    Func<CliWorkerReport, QuestionRequest, CancellationToken, Task<QuestionResponse>> question)
{
    internal async Task ExecuteAsync(CliWorkerReport report, Action<string> progress, CancellationToken token, Action<string>? describeParent = null)
    {
        CliWorkerReportClaim? claim = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var canonical = ResolveCanonicalParent(report.Owner);
            var canonicalId = canonical.Id;
            var persistence = new CliConversationPersistence(canonicalId, canonical.ProjectId);
            var saved = await persistence.LoadStateAsync().ConfigureAwait(false) ?? throw new IOException("The report's parent chat no longer exists.");
            if (!string.Equals(saved.ProjectId ?? "", report.Owner.ProjectId ?? "", StringComparison.OrdinalIgnoreCase)) throw new IOException("The report's parent project changed.");
            describeParent?.Invoke(saved.DisplayName ?? report.Owner.StateId);
            if (persistence.RecoveryNotice != null) throw new InvalidOperationException("Open the recovered parent chat before continuing its reports.");
            var config = CliConfigurationEdit.Clone(configuration());
            var selected = CliModelSelection.Resolve(config, saved.SelectedProviderKey, saved.SelectedModelId, saved.ReasoningEffort);
            config.Llm.Provider = selected.ProviderKey; config.Llm.Model = selected.ModelId; config.Llm.MaxTokens = selected.OutputTokens;
            if (!Path.IsPathFullyQualified(saved.Directory) || !Directory.Exists(saved.Directory)) throw new IOException("The parent working folder is unavailable.");
            var context = new ToolContext { SessionId = saved.SessionId, MessageId = Guid.NewGuid().ToString(), Agent = "chat", ConversationStateId = canonicalId,
                Directory = saved.Directory, Worktree = saved.Worktree, ProjectId = saved.ProjectId, Messages = saved.Messages, IsCloudModel = selected.Provider.IsCloud, CancellationToken = token };
            CliConversationLocation.Resolve(ConfigDatabase.Instance, saved, saved.Directory, saved.ProjectId).Apply(context);
            CliPromptTemplates.Apply(context);
            context.AskPermissionWithCancellationCallback = (request, cancellation) => permission(report, saved.FullPermissionMode, request, cancellation);
            context.AskPermissionCallback = request => permission(report, saved.FullPermissionMode, request, context.CancellationToken);
            var needsAnswer = false;
            context.AskQuestionWithCancellationCallback = async (request, cancellation) =>
            { var answer = await question(report, request, cancellation).ConfigureAwait(false); if (answer.TimedOut) needsAnswer = true; return answer; };
            context.AskQuestionCallback = request => context.AskQuestionWithCancellationCallback(request, context.CancellationToken);
            context.UIMessageCallback = message => progress(message.Content);
            var parent = new CliWorkerParent(new(canonicalId, saved.ProjectId), saved.DisplayName ?? report.Owner.StateId, context.Directory, context.Worktree,
                selected.ProviderKey, selected.ModelId, selected.Effort, saved.FullPermissionMode, selected.Provider.IsCloud,
                string.Join("\n\n", context.Messages.Where(message => message.Role == "system").Select(message => CompressionSupport.StripSummary(message.Content))), saved.CompressionSettings)
            { Configuration = config, WorkerStartAllowed = report.Status != CliWorkerStatus.Stopped };
            IDisposable? parentBinding = null;
            bool Allows(string id) => id == "background_worker" ? parentBinding != null : CliWorkerToolPolicy.Allows(id);
            await CliBackgroundTurnEngine.RunAsync(persistence, context, config, selected, providers, tools, saved.CompressionSettings,
                progress, token, (id, args) => { if (!Allows(id)) CliWorkerToolPolicy.Check(id, args); },
                schemas => schemas.Where(item => Allows(item.Key)).ToDictionary(item => item.Key, item => item.Value),
                () =>
                {
                    Message? message = null;
                    claim = reports.TryClaim(report.Owner, report.Id, captured =>
                    {
                        message = new() { Id = "cli-worker-report-" + captured.Id, Role = "user", Content = CliWorkerReports.Format(captured) };
                        var candidate = persistence.CreateState(context); candidate.Messages = [.. context.Messages, message]; persistence.Checkpoint(candidate);
                    });
                    if (claim != null) context.Messages.Add(message!);
                    return Task.FromResult(claim != null);
                }, completed => { reports.Finish(claim!, completed); return Task.CompletedTask; },
                () => parentBinding = bind(context, parent), () => needsAnswer).ConfigureAwait(false);
        }
        catch
        {
            // A preflight failure must not spin or silently switch the parent/model.
            // Claimed turns retain Processing/Interrupted receipts and recovery data.
            if (claim == null && !token.IsCancellationRequested) reports.Defer(report);
            throw;
        }
    }

    private static (string Id, string? ProjectId) ResolveCanonicalParent(CliWorkerOwner owner)
    {
        // Delivery keys use ordinal case/slash normalization. Resolve only that
        // exact identity, retaining the database's original spelling for writes.
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = ConfigDatabase.Instance.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open(); connection.CreateCollation("CLI_REPORT_OWNER", StringComparer.OrdinalIgnoreCase.Compare);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,ProjectId,IsArchived FROM ConversationState WHERE replace(Id,char(92),'/')=@id COLLATE CLI_REPORT_OWNER LIMIT 2";
        command.Parameters.AddWithValue("@id", owner.StateId.Replace('\\', '/'));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new IOException("The report's parent chat no longer exists.");
        var id = reader.GetString(0);
        var project = reader.IsDBNull(1) ? null : reader.GetString(1);
        if (reader.GetInt64(2) != 0) throw new IOException("Open the archived parent explicitly before continuing its reports.");
        if (!string.Equals(project ?? "", owner.ProjectId ?? "", StringComparison.OrdinalIgnoreCase)) throw new IOException("The report's parent project changed.");
        if (reader.Read()) throw new IOException("The report's parent identity is ambiguous. Open its exact saved chat.");
        return (id, project);
    }
}
