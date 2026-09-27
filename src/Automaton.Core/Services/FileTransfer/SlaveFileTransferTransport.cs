using Automaton.Core.Models;

namespace Automaton.Core.Services.FileTransfer;

/// <summary>
/// File transfer for a device connected as a slave.
///
/// Everything goes up the one socket to the master, which routes it on by the envelope's
/// target — so sending a project to another slave means addressing that slave, even
/// though the master is the only thing this device is connected to.
/// </summary>
public sealed class SlaveFileTransferTransport : IFileTransferTransport, IDisposable
{
    private readonly SlaveConnectionService _connection;
    private readonly DeviceIdentityService _deviceIdentityService;

    public event Action<ConnectionEnvelope, byte[]?>? FileTransferMessageReceived;

    public SlaveFileTransferTransport(SlaveConnectionService connection, DeviceIdentityService deviceIdentityService)
    {
        AutomatonDebug.Log("SlaveFileTransferTransport: Constructor entry");

        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _deviceIdentityService = deviceIdentityService ?? throw new ArgumentNullException(nameof(deviceIdentityService));

        _connection.EnvelopeReceived += OnEnvelopeReceived;
        _connection.BinaryFrameReceived += OnBinaryFrameReceived;

        AutomatonDebug.Log("SlaveFileTransferTransport: Constructor exit");
    }

    public string LocalDeviceId => _deviceIdentityService.LoadOrCreate().DeviceId;

    public string LocalDeviceName => _deviceIdentityService.LoadOrCreate().DeviceName;

    public bool IsConnected => true;

    public async Task SendAsync(string type, object body, string targetDeviceId, CancellationToken cancellationToken = default)
    {
        Validate(type, body, targetDeviceId);

        var json = ConnectionMessageSerializer.Serialize(type, LocalDeviceId, body, targetDeviceId);
        await _connection.SendMessageToDeviceAsync(targetDeviceId, json);
    }

    public async Task SendBinaryAsync(string type, object body, byte[] payload, string targetDeviceId, CancellationToken cancellationToken = default)
    {
        Validate(type, body, targetDeviceId);

        if (payload == null)
        {
            throw new ArgumentNullException(nameof(payload));
        }

        var json = ConnectionMessageSerializer.Serialize(type, LocalDeviceId, body, targetDeviceId);
        await _connection.SendBinaryFrameAsync(ConnectionBinaryFrame.Combine(json, payload));
    }

    private static void Validate(string type, object body, string targetDeviceId)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            throw new ArgumentException("Message type must not be null or empty.", nameof(type));
        }

        if (body == null)
        {
            throw new ArgumentNullException(nameof(body));
        }

        if (string.IsNullOrWhiteSpace(targetDeviceId))
        {
            throw new ArgumentException("A file transfer must be addressed to a device.", nameof(targetDeviceId));
        }
    }

    private void OnEnvelopeReceived(object? sender, ConnectionEnvelope envelope)
    {
        if (envelope == null || !FileTransferMessageTypes.IsFileTransferMessage(envelope.Type))
        {
            return;
        }

        AutomatonDebug.Log($"SlaveFileTransferTransport.OnEnvelopeReceived: {envelope.Type} from {envelope.SourceDeviceId}");
        FileTransferMessageReceived?.Invoke(envelope, null);
    }

    private void OnBinaryFrameReceived(object? sender, BinaryFrameReceivedEventArgs e)
    {
        if (e?.Envelope == null || !FileTransferMessageTypes.IsFileTransferMessage(e.Envelope.Type))
        {
            return;
        }

        FileTransferMessageReceived?.Invoke(e.Envelope, e.Payload);
    }

    public void Dispose()
    {
        _connection.EnvelopeReceived -= OnEnvelopeReceived;
        _connection.BinaryFrameReceived -= OnBinaryFrameReceived;
    }
}
