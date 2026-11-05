using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>One publisher plus one pending refresh, owned by one master-mode lifetime.</summary>
internal sealed class CliTopologyPublication
{
    private readonly Func<CancellationToken, Task> _publish;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _token;
    private TaskCompletionSource? _current;
    private Task _drain = Task.CompletedTask;
    private bool _running, _pending, _closed;
    private int _disposed;
    private Exception? _cancelFailure;

    internal CliTopologyPublication(Func<CancellationToken, Task> publish) { _publish = publish; _token = _stop.Token; }
    internal CancellationToken Token => _token;
    internal bool IsOpen { get { lock (_sync) return !_closed; } }

    // The returned task means the admitted refresh cycle drained, not that any
    // particular peer received it. Repeated requests share this task.
    internal Task Request()
    {
        TaskCompletionSource completion;
        lock (_sync)
        {
            if (_closed) return Task.CompletedTask;
            _pending = true;
            if (_running) return _drain;
            _running = true; _current = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _drain = completion.Task;
        }
        _ = Task.Run(() => RunAsync(completion));
        return completion.Task;
    }

    private async Task RunAsync(TaskCompletionSource completion)
    {
        Exception? failure = null;
        try
        {
            while (true)
            {
                lock (_sync)
                {
                    if (_closed || !_pending) { _running = false; break; }
                    _pending = false;
                }
                await _publish(_token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            failure = ex;
            AutomatonDebug.LogWarning($"[CliMaster] Topology publication failed: {ex.Message}");
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_current, completion)) { _running = false; _pending = false; }
            }
            if (failure == null) completion.TrySetResult();
            else { completion.TrySetException(failure); _ = completion.Task.Exception; }
        }
    }

    internal void Close()
    {
        lock (_sync) { if (_closed) return; _closed = true; _pending = false; }
        try { _stop.Cancel(); } catch (Exception ex) { _cancelFailure = ex; }
    }

    internal async Task StopAsync()
    {
        Close(); Task drain; lock (_sync) drain = _drain;
        try { await drain.ConfigureAwait(false); }
        catch { /* The refresh caller and the publication log already observe failures. */ }
        finally { if (Interlocked.Exchange(ref _disposed, 1) == 0) _stop.Dispose(); }
        if (_cancelFailure != null) throw new InvalidOperationException("Topology publication cancellation failed.", _cancelFailure);
    }
}
