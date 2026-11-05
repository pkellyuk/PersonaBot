using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Workers;

namespace Automaton.Cli.Services;

internal sealed record CliWorkerOwner(string StateId, string? ProjectId = null)
{
    internal bool Matches(CliWorkerOwner other) =>
        string.Equals(StateId.Replace('\\', '/'), other.StateId.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ProjectId ?? "", other.ProjectId ?? "", StringComparison.OrdinalIgnoreCase);
}

internal sealed record CliWorkerParent(CliWorkerOwner Owner, string Name, string Directory, string Worktree,
    string Provider, string Model, string? Effort, bool FullPermission, bool IsCloud, string SystemInstructions,
    ConversationCompressionSettings? Compression = null)
{
    internal AppConfig? Configuration { get; init; }
    internal bool WorkerStartAllowed { get; init; } = true;
}
internal enum CliWorkerStatus { Starting, Running, Succeeded, Failed, Stopped }
internal sealed record CliWorkerSnapshot(string Id, CliWorkerOwner Owner, string StateId, string Title, string Brief,
    CliWorkerStatus Status, string Activity, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    string? Summary, bool Reported, string? ReportError, string Directory, string Provider, string Model, bool ReportRequired = false, bool Recovered = false, bool Reviewed = false)
{
    internal bool IsRunning => Status is CliWorkerStatus.Starting or CliWorkerStatus.Running;
}
internal sealed record CliWorkerRun(string Id, CliWorkerOwner Owner, string StateId, string Title, string Brief, ConversationState Seed)
{
    internal AppConfig? Configuration { get; init; }
}
internal sealed record CliWorkerReport(string Id, CliWorkerOwner Owner, string StateId, string Title, CliWorkerStatus Status, string Summary,
    string Directory, string Provider, string Model);

/// <summary>
/// CLI worker lifetime/admission boundary. Execution, permissions and report
/// delivery are injected so no detached runner can silently rebind a parent.
/// </summary>
internal sealed class CliWorkers : IAsyncDisposable
{
    internal const int MaximumRunning = 16;
    internal const int MaximumRecords = 256;
    internal const int MaximumBriefCharacters = 32_768;
    internal const int MaximumSummaryCharacters = 16_384;
    private readonly CliHostedWork _work;
    private readonly CancellationTokenSource _stop;
    private readonly Func<CliWorkerRun, CancellationToken, Task> _seed;
    private readonly Func<CliWorkerRun, Action<string>, CancellationToken, Task<string?>> _execute;
    private readonly Func<CliWorkerReport, CancellationToken, Task> _report;
    private readonly CliWorkerStore? _store;
    internal string? PersistenceNotice => _store?.Notice;
    private readonly object _sync = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly HashSet<TaskCompletionSource> _retryDeliveries = [];
    private bool _closed;
    private Task? _dispose;
    private sealed class Job(CliWorkerSnapshot snapshot, CancellationToken root)
    {
        internal CliWorkerSnapshot Snapshot = snapshot;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(root);
        internal readonly TaskCompletionSource Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Reporting;
        internal bool StopRequested;
    }

    internal CliWorkers(CliHostedWork work, CancellationToken root,
        Func<CliWorkerRun, CancellationToken, Task> seed,
        Func<CliWorkerRun, Action<string>, CancellationToken, Task<string?>> execute,
        Func<CliWorkerReport, CancellationToken, Task> report, CliWorkerStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(work); ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(execute); ArgumentNullException.ThrowIfNull(report);
        _work = work; _stop = CancellationTokenSource.CreateLinkedTokenSource(root);
        _seed = seed; _execute = execute; _report = report;
        _store = store;
        foreach (var snapshot in store?.Load() ?? [])
        {
            var job = new Job(snapshot, _stop.Token); job.Stop.Dispose(); job.Completed.TrySetResult(); _jobs.Add(snapshot.Id, job);
        }
    }

    internal event Action? Changed;
    internal bool IsRunningState(string stateId)
    { lock (_sync) return _jobs.Values.Any(job => job.Snapshot.IsRunning && string.Equals(job.Snapshot.StateId, stateId.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)); }
    internal IReadOnlyList<CliWorkerSnapshot> ForOwner(CliWorkerOwner owner)
    { lock (_sync) return _jobs.Values.Where(job => job.Snapshot.Owner.Matches(owner)).Select(job => job.Snapshot).OrderByDescending(job => job.StartedAt).ToArray(); }
    internal IReadOnlyList<CliWorkerSnapshot> AllSnapshots()
    { lock (_sync) return _jobs.Values.Select(job => job.Snapshot).OrderByDescending(job => job.StartedAt).ToArray(); }

    internal async Task<CliWorkerSnapshot> StartAsync(CliWorkerParent parent, string title, string brief, CancellationToken token)
    {
        Validate(parent, title, brief); token.ThrowIfCancellationRequested();
        var id = Guid.NewGuid().ToString("N"); var stateId = BackgroundWorkerInfo.WorkerStatePrefix + id;
        var run = new CliWorkerRun(id, parent.Owner, stateId, title.Trim(), brief.Trim(), Seed(parent, title.Trim(), brief.Trim()))
        { Configuration = parent.Configuration == null ? null : CliConfigurationEdit.Clone(parent.Configuration) };
        Job job;
        lock (_sync)
        {
            if (_closed || _stop.IsCancellationRequested) throw new InvalidOperationException("The CLI worker host is closing.");
            if (_store?.Notice is { } notice) throw new InvalidOperationException(notice);
            if (_jobs.Count >= MaximumRecords) throw new InvalidOperationException("Clear finished workers before starting more.");
            if (_jobs.Values.Count(item => item.Snapshot.IsRunning) >= MaximumRunning) throw new InvalidOperationException("The CLI worker capacity is full.");
            if (_jobs.Values.Count(item => item.Snapshot.IsRunning && item.Snapshot.Owner.Matches(parent.Owner)) >= BackgroundWorkerInfo.MaxRunningPerChat)
                throw new InvalidOperationException("This chat already has the maximum running workers.");
            job = new(new(id, parent.Owner, stateId, run.Title, run.Brief, CliWorkerStatus.Starting, "Starting", DateTimeOffset.UtcNow, null, null, false, null,
                parent.Directory, parent.Provider, parent.Model), _stop.Token);
            try { _store?.Save(job.Snapshot, insert: true); }
            catch { job.Stop.Dispose(); throw; }
            _jobs.Add(id, job);
        }
        Notify();
        try
        {
            using var seeding = CancellationTokenSource.CreateLinkedTokenSource(token, job.Stop.Token);
            await _seed(run, seeding.Token).ConfigureAwait(false); seeding.Token.ThrowIfCancellationRequested();
            var admitted = _work.TryRun("CLI background worker", root =>
            {
                // Task.Run otherwise inherits the foreground turn's budget and
                // gets cancelled/drained when that unrelated turn ends.
                if (ExecutionContext.IsFlowSuppressed()) return Task.Run(() => RunAsync(job, run, root));
                using (ExecutionContext.SuppressFlow()) return Task.Run(() => RunAsync(job, run, root));
            });
            if (!admitted) throw new InvalidOperationException("The CLI worker host is closing.");
            lock (_sync) return job.Snapshot;
        }
        catch (Exception ex)
        {
            lock (_sync) job.Snapshot = job.Snapshot with { Status = ex is OperationCanceledException ? CliWorkerStatus.Stopped : CliWorkerStatus.Failed,
                Activity = "Not started", FinishedAt = DateTimeOffset.UtcNow, Summary = "Worker could not start." };
            try { _store?.Save(job.Snapshot); }
            finally { job.Stop.Dispose(); job.Completed.TrySetResult(); Notify(); }
            throw;
        }
    }

    private async Task RunAsync(Job job, CliWorkerRun run, CancellationToken application)
    {
        try
        {
            var (status, summary) = await ExecuteAsync(job, run, application).ConfigureAwait(false);
            Update(job, snapshot => snapshot with { Status = status, Activity = status.ToString(), Summary = summary, FinishedAt = DateTimeOffset.UtcNow });
            if (!application.IsCancellationRequested && !_stop.IsCancellationRequested) await DeliverAsync(job, application).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { Update(job, snapshot => snapshot with { Status = CliWorkerStatus.Failed, Activity = "Failed", FinishedAt = DateTimeOffset.UtcNow,
                Summary = "Worker lifetime failed: " + ex.GetType().Name, ReportError = "Execution lifetime could not be confirmed" }); }
            catch
            {
                lock (_sync) job.Snapshot = job.Snapshot with { Status = CliWorkerStatus.Failed, Activity = "Worker state could not be saved", FinishedAt = DateTimeOffset.UtcNow,
                    Summary = "Worker lifetime/persistence failed. Inspect saved history and workspace; outcomes may be unknown.", ReportError = "Worker state persistence failed; no success was assumed." };
                Notify(); throw;
            }
        }
        finally { job.Stop.Dispose(); job.Completed.TrySetResult(); Notify(); }
    }

    private async Task<(CliWorkerStatus Status, string Summary)> ExecuteAsync(Job job, CliWorkerRun run, CancellationToken application)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(application, _stop.Token, job.Stop.Token);
        await using var budget = new CliExecutionBudget(CliExecutionLimits.Interactive, lifetime.Token);
        using var scope = ExecutionBudgetScope.Enter(budget);
        Update(job, snapshot => snapshot with { Status = CliWorkerStatus.Running, Activity = job.StopRequested ? "Stopping" : "Running", ReportRequired = true });
        try
        {
            budget.Check();
            var summary = await _execute(run, activity => Activity(job, activity), budget.Token).ConfigureAwait(false);
            budget.Check();
            if (budget.HasOutstandingOperations) throw new InvalidOperationException("Worker returned before its managed operations ended.");
            return (CliWorkerStatus.Succeeded, Bound(summary, MaximumSummaryCharacters, "Finished without a visible report."));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        { return (CliWorkerStatus.Stopped, "Stopped before finishing."); }
        catch (Exception ex)
        { return (CliWorkerStatus.Failed, "Worker failed: " + ex.GetType().Name); }
        finally { await budget.DisposeAsync().ConfigureAwait(false); }
    }

    internal bool Stop(CliWorkerOwner owner, string id)
    {
        Job? job;
        lock (_sync)
        {
            if (!_jobs.TryGetValue(id, out job) || !job.Snapshot.Owner.Matches(owner) || !job.Snapshot.IsRunning) return false;
            job.StopRequested = true; job.Snapshot = job.Snapshot with { Activity = "Stopping" };
        }
        Notify();
        try { job.Stop.Cancel(); return true; }
        catch (ObjectDisposedException) { return false; }
        catch (AggregateException) { AutomatonDebug.Log("[CLI workers] A worker cancellation callback failed; cancellation remains requested."); return true; }
    }

    internal Task WaitAsync(CliWorkerOwner owner, string id)
    {
        lock (_sync)
            return _jobs.TryGetValue(id, out var job) && job.Snapshot.Owner.Matches(owner) ? job.Completed.Task : throw new KeyNotFoundException("Worker not found for this chat.");
    }

    internal async Task RetryReportAsync(CliWorkerOwner owner, string id, CancellationToken token)
    {
        Job job;
        TaskCompletionSource delivery;
        lock (_sync)
        {
            if (_closed || _stop.IsCancellationRequested) throw new InvalidOperationException("The CLI worker host is closing.");
            if (!_jobs.TryGetValue(id, out job!) || !job.Snapshot.Owner.Matches(owner)) throw new KeyNotFoundException("Worker not found for this chat.");
            if (job.Snapshot.IsRunning || !job.Completed.Task.IsCompleted) throw new InvalidOperationException("Wait for this worker's current delivery to finish.");
            if (!job.Snapshot.ReportRequired) throw new InvalidOperationException("This worker did not start; there is no report to retry.");
            if (job.Snapshot.Reviewed) throw new InvalidOperationException("This recovered worker was reviewed without delivery. No report will be replayed.");
            delivery = new(TaskCreationOptions.RunContinuationsAsynchronously); _retryDeliveries.Add(delivery);
        }
        try
        {
            await _work.RunAsync("CLI worker report retry", async application =>
            { await DeliverAsync(job, application).ConfigureAwait(false); return true; }, token).ConfigureAwait(false);
        }
        finally { lock (_sync) { _retryDeliveries.Remove(delivery); delivery.TrySetResult(); } }
    }

    private async Task DeliverAsync(Job job, CancellationToken token)
    {
        CliWorkerSnapshot snapshot;
        lock (_sync)
        {
            if (job.Reporting || job.Snapshot.Reported || job.Snapshot.Reviewed || _closed || _stop.IsCancellationRequested) return;
            job.Reporting = true; snapshot = job.Snapshot;
        }
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
            lifetime.CancelAfter(TimeSpan.FromSeconds(15));
            await _report(new(snapshot.Id, snapshot.Owner, snapshot.StateId, snapshot.Title, snapshot.Status, snapshot.Summary ?? "No report",
                snapshot.Directory, snapshot.Provider, snapshot.Model), lifetime.Token).ConfigureAwait(false);
            Update(job, current => current with { Reported = true, ReportError = null });
        }
        catch (Exception ex)
        { Update(job, current => current with { ReportError = ex is OperationCanceledException ? "Delivery cancelled" : "Delivery failed: " + ex.GetType().Name }); }
        finally { lock (_sync) job.Reporting = false; Notify(); }
    }

    internal void AcknowledgeRecovered(CliWorkerOwner owner, string id)
    {
        lock (_sync)
        {
            if (!_jobs.TryGetValue(id, out var job) || !job.Snapshot.Owner.Matches(owner) || !job.Snapshot.Recovered || job.Snapshot.IsRunning ||
                !job.Completed.Task.IsCompleted || job.Reporting || job.Snapshot.Reported || job.Snapshot.Reviewed)
                throw new InvalidOperationException("Only this owner's undelivered recovered worker can be acknowledged.");
            var next = job.Snapshot with { Reviewed = true, ReportError = null, Activity = "Reviewed by user without report delivery" };
            _store?.Save(next); job.Snapshot = next;
        }
        Notify();
    }

    internal int ClearFinished(CliWorkerOwner owner, string? id = null)
    {
        int removed;
        lock (_sync)
        {
            var ids = _jobs.Where(item => (id == null || item.Key == id) && item.Value.Snapshot.Owner.Matches(owner) && !item.Value.Snapshot.IsRunning &&
                item.Value.Completed.Task.IsCompleted && !item.Value.Reporting && (item.Value.Snapshot.Reported || item.Value.Snapshot.Reviewed || !item.Value.Snapshot.ReportRequired)).Select(item => item.Key).ToArray();
            _store?.Remove(owner, ids);
            foreach (var finishedId in ids) _jobs.Remove(finishedId);
            removed = ids.Length;
        }
        if (removed > 0) Notify(); return removed;
    }

    private void Activity(Job job, string activity)
    {
        var text = Bound(activity, 256, "Running");
        lock (_sync) { if (!job.Snapshot.IsRunning || job.StopRequested || job.Snapshot.Activity == text) return; job.Snapshot = job.Snapshot with { Activity = text }; }
        Notify();
    }
    private void Update(Job job, Func<CliWorkerSnapshot, CliWorkerSnapshot> update)
    {
        lock (_sync) { var next = update(job.Snapshot); _store?.Save(next); job.Snapshot = next; }
        Notify();
    }
    private void Notify()
    {
        var listeners = Changed;
        if (listeners == null) return;
        foreach (Action listener in listeners.GetInvocationList())
            try { listener(); } catch (Exception ex) { AutomatonDebug.Log($"[CLI workers] Observer failed: {ex.GetType().Name}"); }
    }
    private static string Bound(string? text, int maximum, string fallback) => string.IsNullOrWhiteSpace(text) ? fallback : text.Length <= maximum ? text : text[..maximum];

    private static void Validate(CliWorkerParent parent, string title, string brief)
    {
        if (!parent.WorkerStartAllowed || !parent.IsCloud || BackgroundWorkerInfo.IsWorkerChat(parent.Owner.StateId)) throw new InvalidOperationException("Only an eligible saved cloud-model chat can start workers; stopped reports and workers cannot start workers.");
        if (string.IsNullOrWhiteSpace(parent.Owner.StateId) || parent.Owner.StateId.Length > 1024 || parent.Owner.StateId.Any(char.IsControl) ||
            (parent.Owner.ProjectId?.Length ?? 0) > 256 || parent.Owner.ProjectId?.Any(char.IsControl) == true) throw new ArgumentException("A captured local chat owner is required.");
        if (string.IsNullOrWhiteSpace(title) || title.Length > 128 || title.Any(char.IsControl)) throw new ArgumentException("Use a title of 1–128 characters without controls.");
        if (string.IsNullOrWhiteSpace(brief) || brief.Length > MaximumBriefCharacters) throw new ArgumentException("Use a worker brief of 1–32768 characters.");
        if (parent.SystemInstructions.Length > 262_144) throw new ArgumentException("Worker system instructions exceed the allowance.");
        if (string.IsNullOrWhiteSpace(parent.Provider) || parent.Provider.Length > 256 || string.IsNullOrWhiteSpace(parent.Model) || parent.Model.Length > 1024 ||
            (parent.Effort?.Length ?? 0) > 32 || parent.Provider.Any(char.IsControl) || parent.Model.Any(char.IsControl) || parent.Effort?.Any(char.IsControl) == true)
            throw new ArgumentException("A captured provider/model selection is required.");
        if (parent.Directory.Length > 32768 || parent.Worktree.Length > 32768 || !Path.IsPathFullyQualified(parent.Directory) || !Directory.Exists(parent.Directory) ||
            !string.IsNullOrEmpty(parent.Worktree) && !Path.IsPathFullyQualified(parent.Worktree))
            throw new ArgumentException("A worker needs its parent's existing absolute working folder.");
    }

    private static ConversationState Seed(CliWorkerParent parent, string title, string brief) => new()
    {
        SessionId = Guid.NewGuid().ToString(), Agent = "background-worker", DisplayName = "Worker: " + title,
        Directory = parent.Directory, Worktree = parent.Worktree, ProjectId = parent.Owner.ProjectId,
        SelectedProviderKey = parent.Provider, SelectedModelId = parent.Model, ReasoningEffort = parent.Effort,
        FullPermissionMode = parent.FullPermission,
        CompressionSettings = parent.Compression == null ? null : new() { ContextLimitTokens = parent.Compression.ContextLimitTokens,
            RecentMessagesToKeep = parent.Compression.RecentMessagesToKeep, SummaryMaxCharacters = parent.Compression.SummaryMaxCharacters },
        Messages = [new() { Id = Guid.NewGuid().ToString(), Role = "system", Content = parent.SystemInstructions +
            "\n\nYou are a background worker for another chat. Follow the supplied brief and original system instructions. " +
            "Work independently, do not start workers, and finish with a concise report of changes, checks and remaining work." },
            new() { Id = Guid.NewGuid().ToString(), Role = "user", Content = brief }]
    };

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (_sync)
        {
            if (_dispose != null) return new(_dispose);
            _closed = true; completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _dispose = completion.Task;
        }
        _ = FinishDisposalAsync(completion); return new(completion.Task);
    }
    private async Task FinishDisposalAsync(TaskCompletionSource completion)
    { try { await DisposeCoreAsync().ConfigureAwait(false); completion.TrySetResult(); } catch (Exception ex) { completion.TrySetException(ex); } }
    private async Task DisposeCoreAsync()
    {
        Task[] pending;
        lock (_sync) { _closed = true; pending = _jobs.Values.Select(job => job.Completed.Task).Concat(_retryDeliveries.Select(delivery => delivery.Task)).ToArray(); }
        try { _stop.Cancel(); }
        catch (AggregateException) { AutomatonDebug.Log("[CLI workers] A shutdown cancellation callback failed; draining workers."); }
        finally { try { await Task.WhenAll(pending).ConfigureAwait(false); } finally { _stop.Dispose(); } }
    }
}
