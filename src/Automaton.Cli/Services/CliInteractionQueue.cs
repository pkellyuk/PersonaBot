namespace Automaton.Cli.Services;

/// <summary>Serializes terminal prompts and cancels active/queued waits on shutdown.</summary>
internal sealed class CliInteractionQueue : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private int _closed;

    internal bool IsClosed => Volatile.Read(ref _closed) != 0;

    internal async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> prompt, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            return await prompt(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal void Complete()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _shutdown.Cancel();
        }
    }

    public void Dispose() => Complete();
}
