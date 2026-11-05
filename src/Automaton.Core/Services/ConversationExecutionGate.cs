using System.Collections.Concurrent;

namespace Automaton.Core.Services;

/// <summary>
/// Serialises turns on the same conversation within this process. A scheduled calendar run and a
/// remote turn both load, mutate and save the same state file; without this they would race and
/// one of them would silently overwrite the other's messages. The gate is per state id and
/// in-process only; cross-process exclusion for scheduled runs is the database run claim.
/// </summary>
public static class ConversationExecutionGate
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    /// <summary>Acquires exclusive use immediately, or returns null when a turn owns it. Never queues work.</summary>
    public static IDisposable? TryEnter(string stateId)
    {
        if (string.IsNullOrWhiteSpace(stateId)) throw new ArgumentException("stateId is required", nameof(stateId));
        var gate = Gates.GetOrAdd(stateId, _ => new SemaphoreSlim(1, 1));
        return gate.Wait(0) ? new Lease(stateId, gate) : null;
    }

    /// <summary>Waits for exclusive use of the conversation. Dispose the lease to release it.</summary>
    public static async Task<IDisposable> EnterAsync(string stateId, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(stateId))
        {
            throw new ArgumentException("stateId is required", nameof(stateId));
        }

        var gate = Gates.GetOrAdd(stateId, _ => new SemaphoreSlim(1, 1));
        var waited = gate.CurrentCount == 0;
        if (waited)
        {
            AutomatonDebug.Log($"ConversationExecutionGate.EnterAsync: {stateId} is busy; waiting");
        }

        await gate.WaitAsync(token).ConfigureAwait(false);
        AutomatonDebug.Log($"ConversationExecutionGate.EnterAsync: entered {stateId}{(waited ? " after waiting" : string.Empty)}");
        return new Lease(stateId, gate);
    }

    private sealed class Lease : IDisposable
    {
        private readonly string _stateId;
        private readonly SemaphoreSlim _gate;
        private int _disposed;

        public Lease(string stateId, SemaphoreSlim gate)
        {
            _stateId = stateId;
            _gate = gate;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _gate.Release();
            AutomatonDebug.Log($"ConversationExecutionGate: released {_stateId}");
        }
    }
}
