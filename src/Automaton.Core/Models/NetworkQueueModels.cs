namespace Automaton.Core.Models;

public sealed class RemoteSessionQueueSnapshotItem
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string SourceDeviceId { get; set; } = string.Empty;
    public string? TargetDeviceId { get; set; }
    public string? SessionId { get; set; }
    public string? ReplyTo { get; set; }
    public DateTime TimestampUtc { get; set; }
    public string BodyJson { get; set; } = string.Empty;
}
