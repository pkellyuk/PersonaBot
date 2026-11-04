namespace Automaton.Core.Models;

public sealed class RemoteDeviceSession
{
    public string SessionId { get; set; } = Guid.NewGuid().ToString();
    public string RemoteDeviceId { get; set; } = string.Empty;
    public string RemoteDeviceName { get; set; } = string.Empty;
    public List<RemoteDeviceSessionMessage> Messages { get; set; } = [];
    public bool DiagnosticHistoryTruncated { get; set; }
}

public sealed class RemoteDeviceSessionMessage
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Direction { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}
