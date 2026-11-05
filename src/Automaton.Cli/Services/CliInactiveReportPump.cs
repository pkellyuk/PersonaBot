using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed record CliReportTurnSnapshot(string Id, CliWorkerOwner Owner, string Name, string Activity);

/// <summary>Bounded automatic delivery for parents not loaded in the terminal.</summary>
internal sealed class CliInactiveReportPump : IAsyncDisposable
{
    internal const int MaximumActive = 4;
    private readonly object _sync = new();
    private readonly CliWorkerReports _reports;
    private readonly CliConversationActivity _activity;
    private readonly CliHostedWork _work;
    private readonly Func<CliWorkerReport, Action<string>, Action<string>, CancellationToken, Task> _execute;
    private readonly CancellationTokenSource _stop;
    private readonly Dictionary<string, Job> _jobs = [];
    private readonly Timer _timer;
    private int _dispatching;
    private bool _closed;
    private Task? _disposal;
    private sealed class Job(CliWorkerReport report, IDisposable ownership, CancellationToken token)
    {
        internal readonly CliWorkerReport Report = report;
        internal readonly IDisposable Ownership = ownership;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CliReportTurnSnapshot Snapshot = new(report.Id, report.Owner, report.Owner.StateId, "Starting report turn");
        internal bool Stopping;
    }
    internal CliInactiveReportPump(CliWorkerReports reports, CliConversationActivity activity, CliHostedWork work,
        Func<CliWorkerReport, Action<string>, Action<string>, CancellationToken, Task> execute, CancellationToken token, bool automatic = true)
    {
        _reports = reports; _activity = activity; _work = work; _execute = execute;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _timer = new Timer(_ => Wake(), null, automatic ? 1000 : Timeout.Infinite, automatic ? 1000 : Timeout.Infinite);
    }
    internal IReadOnlyList<CliReportTurnSnapshot> Active { get { lock (_sync) return _jobs.Values.Select(job => job.Snapshot).ToArray(); } }
    internal void Wake()
    {
        lock (_sync) if (_closed || _stop.IsCancellationRequested) return;
        if (Interlocked.Exchange(ref _dispatching, 1) != 0) return;
        if (!_work.TryRun("CLI report dispatch", token => Task.Run(() => DispatchAsync(token)))) Interlocked.Exchange(ref _dispatching, 0);
    }
    internal Task DispatchAsync(CancellationToken token = default)
    {
        try
        {
            foreach (var owner in _reports.PendingOwners())
            {
                token.ThrowIfCancellationRequested();
                lock (_sync) if (_closed || _stop.IsCancellationRequested || _jobs.Count >= MaximumActive) break;
                var ownership = _activity.TryBeginBackground(owner.StateId); if (ownership == null) continue;
                Job? job = null;
                try
                {
                    var report = _reports.Peek(owner); if (report == null) continue;
                    lock (_sync)
                    {
                        if (_closed || _stop.IsCancellationRequested || _jobs.Count >= MaximumActive || _jobs.ContainsKey(report.Id)) continue;
                        job = new(report, ownership, _stop.Token); _jobs.Add(report.Id, job);
                    }
                    var accepted = _work.TryRun("CLI inactive parent report", hostToken =>
                    {
                        if (ExecutionContext.IsFlowSuppressed()) return Task.Run(() => RunAsync(job, hostToken));
                        using (ExecutionContext.SuppressFlow()) return Task.Run(() => RunAsync(job, hostToken));
                    });
                    if (!accepted) Finish(job);
                }
                finally { if (job == null) ownership.Dispose(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _stop.IsCancellationRequested) { }
        finally { Interlocked.Exchange(ref _dispatching, 0); }
        return Task.CompletedTask;
    }
    private async Task RunAsync(Job job, CancellationToken hostToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(job.Stop.Token, hostToken);
        try
        {
            await _execute(job.Report,
                message => { lock (_sync) if (!job.Stopping) job.Snapshot = job.Snapshot with { Activity = Clean(message) }; },
                name => { lock (_sync) job.Snapshot = job.Snapshot with { Name = Clean(name) }; }, lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (job.Stopping && !_stop.IsCancellationRequested) _reports.Defer(job.Report);
            AutomatonDebug.Log("[CLI reports] Parent continuation ended: " + ex.GetType().Name);
        }
        finally { Finish(job); }
    }
    private static string Clean(string value) => string.Concat(value.Where(character => !char.IsControl(character)).Take(256));
    private void Finish(Job job)
    {
        lock (_sync)
        {
            _jobs.Remove(job.Report.Id); job.Ownership.Dispose(); job.Stop.Dispose(); job.Done.TrySetResult();
        }
    }
    internal bool Stop(CliReportTurnSnapshot target)
    {
        Job? job;
        lock (_sync)
        {
            if (!_jobs.TryGetValue(target.Id, out job) || !job.Report.Owner.Matches(target.Owner)) return false;
            job.Stopping = true; job.Snapshot = job.Snapshot with { Activity = "Stopping report turn" };
        }
        try { job.Stop.Cancel(); } catch (ObjectDisposedException) { return false; }
        catch (AggregateException) { AutomatonDebug.Log("[CLI reports] A cancellation callback failed; report work is draining."); }
        return true;
    }
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (_sync)
        {
            if (_disposal != null) return new(_disposal);
            _closed = true; _timer.Dispose(); completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _disposal = completion.Task;
        }
        _ = DisposeCoreAsync(completion); return new(completion.Task);
    }
    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            Task[] pending; lock (_sync) pending = _jobs.Values.Select(job => job.Done.Task).ToArray();
            try { _stop.Cancel(); }
            catch (AggregateException) { AutomatonDebug.Log("[CLI reports] A shutdown callback failed; draining parent continuations."); }
            finally { await Task.WhenAll(pending).ConfigureAwait(false); }
            _stop.Dispose(); completion.TrySetResult();
        }
        catch (Exception ex) { completion.TrySetException(ex); }
    }
}
