using System.Diagnostics;

namespace Automaton.Cli.Services;

internal sealed class CliProcessHost : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly HashSet<CliOwnedProcess> _processes = [];
    private readonly CancellationTokenSource _lifetime;
    private Task? _dispose;
    internal CancellationToken Token { get; }
    internal CliProcessHost(CancellationToken shutdown = default)
    { _lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown); Token = _lifetime.Token; }
    internal CliOwnedProcess Start(ProcessStartInfo start, CancellationToken token)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_dispose != null, this); Token.ThrowIfCancellationRequested(); token.ThrowIfCancellationRequested();
            if (_processes.Count >= 32) throw new InvalidOperationException("The CLI already owns 32 native process trees. Stop a job/browser before starting another.");
            var process = CliOwnedProcess.Start(start, token); _processes.Add(process);
            process.Released = () => { lock (_sync) _processes.Remove(process); };
            return process;
        }
    }
    public ValueTask DisposeAsync() { lock (_sync) return new(_dispose ??= StopAsync()); }
    private async Task StopAsync()
    {
        _lifetime.Cancel();
        var processes = _processes.ToArray();
        try { await Task.WhenAll(processes.Select(process => process.DisposeAsync().AsTask())).ConfigureAwait(false); }
        finally { _lifetime.Dispose(); }
    }
}
