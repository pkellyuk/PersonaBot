using System;
using System.Threading.Tasks;

namespace Automaton.Core.Services;

public interface IScreenViewCoordinator
{
    Task SendMessageToDeviceAsync(string deviceId, string json);
    Task BroadcastToPeersAsync(string json);
    event EventHandler<ScreenFrameReceivedEventArgs>? ScreenFrameReceived;
}

public class ScreenFrameReceivedEventArgs : EventArgs
{
    public byte[] JpegData { get; set; } = Array.Empty<byte>();
    public string SourceDeviceId { get; set; } = string.Empty;
    public long TimestampUtc { get; set; }
}
