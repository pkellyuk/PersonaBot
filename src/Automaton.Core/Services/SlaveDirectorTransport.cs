using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// A binary frame that is not a screen frame: the envelope header and its payload.
/// </summary>
public sealed class BinaryFrameReceivedEventArgs : EventArgs
{
    public required ConnectionEnvelope Envelope { get; init; }
    public required byte[] Payload { get; init; }
}

/// <summary>
/// Director transport for a device connected as a slave.
///
/// Everything goes up the one socket to the master, which routes it on by the
/// envelope's target - so replying to a phone means addressing the phone, not the
/// master, even though the master is the only thing this device is connected to.
/// </summary>
public sealed class SlaveDirectorTransport : IDirectorRemoteTransport, IDisposable
{
    private readonly SlaveConnectionService _connection;
    private readonly DeviceIdentityService _deviceIdentityService;

    public event Action<ConnectionEnvelope, byte[]?>? DirectorMessageReceived;

    public SlaveDirectorTransport(SlaveConnectionService connection, DeviceIdentityService deviceIdentityService)
    {
        AutomatonDebug.Log("SlaveDirectorTransport: Constructor entry");

        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _deviceIdentityService = deviceIdentityService ?? throw new ArgumentNullException(nameof(deviceIdentityService));

        _connection.EnvelopeReceived += OnEnvelopeReceived;
        _connection.BinaryFrameReceived += OnBinaryFrameReceived;

        // Tell the master this device can serve a Director, so a remote client's picker
        // lists it. Existing for a device that never says so would be pointless.
        _connection.HostsDirector = true;

        AutomatonDebug.Log("SlaveDirectorTransport: Constructor exit");
    }

    public string LocalDeviceId => _deviceIdentityService.LoadOrCreate().DeviceId;

    public bool IsConnected => true;

    public async Task SendAsync(string type, object body, string targetDeviceId, string? replyTo = null)
    {
        AutomatonDebug.Log($"SlaveDirectorTransport.SendAsync: Entry - type={type}, target={targetDeviceId}");

        if (string.IsNullOrWhiteSpace(type))
        {
            AutomatonDebug.LogError("SlaveDirectorTransport.SendAsync: type is null or empty");
            throw new ArgumentException("Message type must not be null or empty.", nameof(type));
        }

        if (body == null)
        {
            AutomatonDebug.LogError("SlaveDirectorTransport.SendAsync: body is null");
            throw new ArgumentNullException(nameof(body));
        }

        if (string.IsNullOrWhiteSpace(targetDeviceId))
        {
            AutomatonDebug.LogError("SlaveDirectorTransport.SendAsync: targetDeviceId is null or empty");
            throw new ArgumentException("A director reply must be addressed to a device.", nameof(targetDeviceId));
        }

        var json = ConnectionMessageSerializer.Serialize(type, LocalDeviceId, body, targetDeviceId, replyTo);
        await _connection.SendMessageToDeviceAsync(targetDeviceId, json);

        AutomatonDebug.Log("SlaveDirectorTransport.SendAsync: Exiting");
    }

    public async Task SendBinaryAsync(string type, object body, byte[] payload, string targetDeviceId, string? replyTo = null)
    {
        AutomatonDebug.Log($"SlaveDirectorTransport.SendBinaryAsync: Entry - type={type}, target={targetDeviceId}, payloadBytes={payload?.Length ?? -1}");

        if (string.IsNullOrWhiteSpace(type))
        {
            AutomatonDebug.LogError("SlaveDirectorTransport.SendBinaryAsync: type is null or empty");
            throw new ArgumentException("Message type must not be null or empty.", nameof(type));
        }

        if (body == null)
        {
            AutomatonDebug.LogError("SlaveDirectorTransport.SendBinaryAsync: body is null");
            throw new ArgumentNullException(nameof(body));
        }

        if (payload == null || payload.Length == 0)
        {
            AutomatonDebug.LogError("SlaveDirectorTransport.SendBinaryAsync: payload is null or empty");
            throw new ArgumentException("Payload must not be null or empty.", nameof(payload));
        }

        if (string.IsNullOrWhiteSpace(targetDeviceId))
        {
            AutomatonDebug.LogError("SlaveDirectorTransport.SendBinaryAsync: targetDeviceId is null or empty");
            throw new ArgumentException("A director reply must be addressed to a device.", nameof(targetDeviceId));
        }

        var json = ConnectionMessageSerializer.Serialize(type, LocalDeviceId, body, targetDeviceId, replyTo);
        await _connection.SendBinaryFrameAsync(ConnectionBinaryFrame.Combine(json, payload));

        AutomatonDebug.Log("SlaveDirectorTransport.SendBinaryAsync: Exiting");
    }

    private void OnEnvelopeReceived(object? sender, ConnectionEnvelope envelope)
    {
        if (envelope == null)
        {
            return;
        }

        if (!DirectorProtocol.IsDirectorMessage(envelope.Type))
        {
            return;
        }

        AutomatonDebug.Log($"SlaveDirectorTransport.OnEnvelopeReceived: {envelope.Type} from {envelope.SourceDeviceId}");
        DirectorMessageReceived?.Invoke(envelope, null);
    }

    private void OnBinaryFrameReceived(object? sender, BinaryFrameReceivedEventArgs e)
    {
        if (e?.Envelope == null)
        {
            return;
        }

        if (!DirectorProtocol.IsDirectorMessage(e.Envelope.Type))
        {
            return;
        }

        AutomatonDebug.Log($"SlaveDirectorTransport.OnBinaryFrameReceived: {e.Envelope.Type} from {e.Envelope.SourceDeviceId}, bytes={e.Payload.Length}");
        DirectorMessageReceived?.Invoke(e.Envelope, e.Payload);
    }

    public void Dispose()
    {
        AutomatonDebug.Log("SlaveDirectorTransport.Dispose: Entry");
        _connection.EnvelopeReceived -= OnEnvelopeReceived;
        _connection.BinaryFrameReceived -= OnBinaryFrameReceived;
        AutomatonDebug.Log("SlaveDirectorTransport.Dispose: Exit");
    }
}
