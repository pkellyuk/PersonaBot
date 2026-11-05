namespace Automaton.Cli.Services;

/// <summary>One queued refresh, reading current data when it runs; no captured snapshots.</summary>
internal sealed class CliUiRefreshCoalescer(Action<Action> post, Action<bool> refresh)
{
    private readonly object _gate = new();
    private bool _queued, _poll, _stopped;
    internal void Request(bool poll = false)
    {
        lock (_gate)
        {
            if (_stopped) return;
            _poll |= poll;
            if (_queued) return;
            _queued = true;
        }
        try { post(Flush); }
        catch { lock (_gate) _queued = false; throw; }
    }
    private void Flush()
    {
        bool poll;
        lock (_gate)
        {
            _queued = false;
            if (_stopped) return;
            poll = _poll; _poll = false;
        }
        refresh(poll);
    }
    internal void Stop() { lock (_gate) { _stopped = true; _poll = false; } }
}
