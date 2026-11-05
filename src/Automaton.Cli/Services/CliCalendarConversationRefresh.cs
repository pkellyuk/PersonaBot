namespace Automaton.Cli.Services;

/// <summary>Tracks only this host's calendar writes to its currently loaded chat.</summary>
internal sealed class CliCalendarConversationRefresh
{
    private readonly object _sync = new();
    private readonly Dictionary<string, (string State, string Run, TaskCompletionSource Done)> _running = [];
    private (string State, long Revision)? _completed;

    internal void Started(string taskId, string stateId, string runId)
    {
        lock (_sync) _running.TryAdd(taskId, (stateId, runId, new(TaskCreationOptions.RunContinuationsAsynchronously)));
    }

    internal void Finished(string taskId, string? stateId, string? runId, long? revision, bool active)
    {
        lock (_sync)
        {
            if (_running.Remove(taskId, out var pending))
            {
                if (active && stateId == pending.State && runId == pending.Run && revision.HasValue)
                    _completed = (pending.State, revision.Value);
                pending.Done.TrySetResult();
            }
        }
    }

    internal async Task<long?> RevisionAsync(string stateId, CancellationToken token)
    {
        Task[] pending;
        lock (_sync) pending = _running.Values.Where(item => item.State == stateId).Select(item => item.Done.Task).ToArray();
        if (pending.Length > 0) await Task.WhenAll(pending).WaitAsync(token);
        lock (_sync) return _completed is { } completed && completed.State == stateId ? completed.Revision : null;
    }

    internal void Consumed(string stateId, long revision)
    {
        lock (_sync)
            if (_completed is { } completed && completed.State == stateId && completed.Revision == revision) _completed = null;
    }
}
