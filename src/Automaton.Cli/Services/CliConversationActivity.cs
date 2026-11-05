namespace Automaton.Cli.Services;

/// <summary>Prevents background writers from racing a loaded or opening local chat.</summary>
internal sealed class CliConversationActivity
{
    private readonly object _sync = new();
    private readonly Dictionary<string, BackgroundLease> _background = [];
    private readonly Dictionary<string, int> _opening = [];
    private string? _loaded;
    private static string Key(string id) => id.Replace('\\', '/').ToUpperInvariant();

    internal void SetLoaded(string? stateId) { lock (_sync) _loaded = stateId == null ? null : Key(stateId); }
    internal IDisposable? TryBeginBackground(string stateId)
    {
        var key = Key(stateId);
        lock (_sync)
        {
            if (_loaded == key || _opening.ContainsKey(key) || _background.ContainsKey(key)) return null;
            var lease = new BackgroundLease(this, key); _background.Add(key, lease); return lease;
        }
    }
    internal async Task<IDisposable> BeginOpeningAsync(string stateId, CancellationToken token)
    {
        var key = Key(stateId); Task completed;
        lock (_sync)
        {
            _opening[key] = _opening.GetValueOrDefault(key) + 1;
            completed = _background.TryGetValue(key, out var active) ? active.Done.Task : Task.CompletedTask;
        }
        var lease = new OpeningLease(this, key);
        try { await completed.WaitAsync(token).ConfigureAwait(false); return lease; }
        catch { lease.Dispose(); throw; }
    }
    private sealed class BackgroundLease(CliConversationActivity owner, string key) : IDisposable
    {
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose()
        {
            lock (owner._sync)
            {
                if (owner._background.TryGetValue(key, out var current) && ReferenceEquals(current, this))
                { owner._background.Remove(key); Done.TrySetResult(); }
            }
        }
    }
    private sealed class OpeningLease(CliConversationActivity owner, string key) : IDisposable
    {
        private bool _closed;
        public void Dispose()
        {
            lock (owner._sync)
            {
                if (_closed) return; _closed = true;
                if (owner._opening[key] == 1) owner._opening.Remove(key); else owner._opening[key]--;
            }
        }
    }
}
