using Automaton.Core.Models;

namespace Automaton.Core.Services;

public sealed class ConnectionRuntimeStatusService
{
    private readonly object _lock = new();
    private ConnectionRuntimeStatus _status = new();

    public event EventHandler? StatusChanged;

    public ConnectionRuntimeStatus Current
    {
        get
        {
            AutomatonDebug.Log("ConnectionRuntimeStatusService.Current: Get entry");
            lock (_lock)
            {
                var result = Clone(_status);
                AutomatonDebug.Log($"ConnectionRuntimeStatusService.Current: Get exit - state={result.State}, mode={result.Mode}");
                return result;
            }
        }
    }

    public void Update(ConnectionMode mode, ConnectionRuntimeState state, string message, string? endpoint = null)
    {
        AutomatonDebug.Log($"ConnectionRuntimeStatusService.Update: Entry - mode={mode}, state={state}, endpoint={endpoint}");
        lock (_lock)
        {
            _status = new ConnectionRuntimeStatus
            {
                Mode = mode,
                State = state,
                Message = message,
                Endpoint = endpoint,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
        AutomatonDebug.Log("ConnectionRuntimeStatusService.Update: Exiting");
    }

    private static ConnectionRuntimeStatus Clone(ConnectionRuntimeStatus status)
    {
        return new ConnectionRuntimeStatus
        {
            Mode = status.Mode,
            State = status.State,
            Message = status.Message,
            Endpoint = status.Endpoint,
            UpdatedAt = status.UpdatedAt
        };
    }
}
