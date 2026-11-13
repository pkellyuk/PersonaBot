namespace PersonaBot;

/// <summary>Pauses at action boundaries, allowing an in-flight tool to finish safely.</summary>
public sealed class RunControl
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _action = new(1, 1);
    private TaskCompletionSource? _resume;
    public bool IsPaused { get { lock (_sync) return _resume != null; } }

    public async Task PauseAsync(CancellationToken token)
    {
        lock (_sync) _resume ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _action.WaitAsync(token);
        _action.Release();
    }

    public void Resume()
    {
        lock (_sync) { var resume = _resume; _resume = null; resume?.TrySetResult(); }
    }

    public async Task WaitAsync(CancellationToken token)
    {
        while (true)
        {
            Task? wait;
            lock (_sync) wait = _resume?.Task;
            if (wait == null) { token.ThrowIfCancellationRequested(); return; }
            await wait.WaitAsync(token);
        }
    }

    public async Task<T> ActAsync<T>(Func<Task<T>> action, CancellationToken token)
    {
        while (true)
        {
            await WaitAsync(token);
            await _action.WaitAsync(token);
            try
            {
                if (IsPaused) continue;
                return await action();
            }
            finally { _action.Release(); }
        }
    }

    /// <summary>Operator input shares the action lock, but remains available while AI is paused.</summary>
    public async Task OperatorActAsync(Func<Task> action, CancellationToken token)
    {
        await _action.WaitAsync(token);
        try { token.ThrowIfCancellationRequested(); await action(); }
        finally { _action.Release(); }
    }
}
