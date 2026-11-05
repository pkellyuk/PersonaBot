using System.Diagnostics;
using Automaton.Core.Interfaces;

namespace Automaton.Cli.Services;

internal sealed record CliBackgroundSnapshot(string JobId, string Description, string Command, string WorkingDirectory, string Status,
    bool IsRunning, int ProcessId, int? ExitCode, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, CliProcessOutput Stdout, CliProcessOutput Stderr, string? Error);

internal sealed class CliBackgroundProcesses(CliProcessHost host) : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private bool _disposed;
    private Task? _dispose;
    private sealed class Job(string id, string description, string command, string directory, CliOwnedProcess process, CancellationTokenSource stop)
    {
        internal readonly string Id = id, Description = description, Command = command, Directory = directory;
        internal readonly CliOwnedProcess Process = process;
        internal readonly CancellationTokenSource Stop = stop;
        internal Task Completion = Task.CompletedTask;
        internal volatile string Status = "running";
        internal string? Error;
        internal DateTimeOffset? EndedAt;
    }
    internal CliBackgroundSnapshot Start(ProcessStartInfo start, string description, string command, int timeoutMs, Action<UIMessage>? notify, CancellationToken token)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this); token.ThrowIfCancellationRequested();
            foreach (var old in _jobs.Values.Where(item => item.Completion.IsCompleted).OrderByDescending(item => item.EndedAt).Skip(63).ToList()) { _jobs.Remove(old.Id); old.Stop.Dispose(); }
            var process = host.Start(start, token); var stop = CancellationTokenSource.CreateLinkedTokenSource(host.Token); stop.CancelAfter(timeoutMs);
            var job = new Job(Guid.NewGuid().ToString("N"), description, command, start.WorkingDirectory, process, stop); _jobs.Add(job.Id, job);
            job.Completion = MonitorAsync(job, notify);
            return Snapshot(job);
        }
    }
    private async Task MonitorAsync(Job job, Action<UIMessage>? notify)
    {
        try
        {
            await job.Process.Completion.WaitAsync(job.Stop.Token).ConfigureAwait(false);
            job.Status = "completed";
        }
        catch (OperationCanceledException) { job.Status = host.Token.IsCancellationRequested || job.Status == "cancelling" ? "cancelled" : "timeout"; }
        catch (Exception ex) { job.Status = "failed"; job.Error = ex.Message; }
        finally
        {
            try { await job.Process.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { job.Status = "failed"; job.Error = ex.Message; }
            job.EndedAt = DateTimeOffset.UtcNow;
            if (!_disposed && !host.Token.IsCancellationRequested)
                try { notify?.Invoke(new UIMessage { Type = UIMessageType.StatusUpdate, ToolName = "shell", Role = "tool", Content = $"Background job {job.Id}: {job.Status}", IsError = job.Status != "completed" || job.Process.ExitCode != 0 }); } catch (Exception) { }
        }
    }
    private Job Find(string id) { lock (_sync) return _jobs.GetValueOrDefault(id) ?? throw new KeyNotFoundException("Background job not found in this CLI process."); }
    private static CliBackgroundSnapshot Snapshot(Job job) => new(job.Id, job.Description, job.Command, job.Directory, job.Status,
        !job.Completion.IsCompleted, job.Process.ProcessId, job.Process.ExitCode, job.Process.StartedAt, job.EndedAt, job.Process.Stdout, job.Process.Stderr, job.Error);
    internal CliBackgroundSnapshot Status(string id) => Snapshot(Find(id));
    internal async Task<CliBackgroundSnapshot> WaitAsync(string id, int timeoutMs, CancellationToken token)
    {
        var job = Find(id); using var stop = CancellationTokenSource.CreateLinkedTokenSource(token); stop.CancelAfter(timeoutMs);
        try { await job.Completion.WaitAsync(stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        return Snapshot(job);
    }
    internal async Task<CliBackgroundSnapshot> CancelAsync(string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var job = Find(id);
        if (!job.Completion.IsCompleted) { job.Status = "cancelling"; job.Stop.Cancel(); }
        await job.Completion.ConfigureAwait(false); return Snapshot(job);
    }
    public ValueTask DisposeAsync() { lock (_sync) return new(_dispose ??= StopAsync()); }
    private async Task StopAsync()
    {
        Job[] jobs; lock (_sync) { _disposed = true; jobs = _jobs.Values.ToArray(); }
        foreach (var job in jobs) if (!job.Completion.IsCompleted) { job.Status = "cancelling"; job.Stop.Cancel(); }
        await Task.WhenAll(jobs.Select(job => job.Completion)).ConfigureAwait(false);
        foreach (var job in jobs) job.Stop.Dispose();
    }
}
