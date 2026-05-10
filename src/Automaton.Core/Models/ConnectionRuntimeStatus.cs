namespace Automaton.Core.Models;

public enum ConnectionRuntimeState
{
    Idle,
    Starting,
    Listening,
    Connecting,
    Authenticating,
    Connected,
    Error
}

public sealed class ConnectionRuntimeStatus
{
    public ConnectionMode Mode { get; set; } = ConnectionMode.None;
    public ConnectionRuntimeState State { get; set; } = ConnectionRuntimeState.Idle;
    public string Message { get; set; } = "Connection mode is disabled.";
    public string? Endpoint { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
