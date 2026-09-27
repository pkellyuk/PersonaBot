using System;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.FileTransfer;

namespace Automaton.Desktop.Services;

/// <summary>
/// File transfer for the device running the master server: the other devices are
/// connected directly to it, so frames go straight down their own socket.
/// </summary>
public sealed class MasterFileTransferTransport : IFileTransferTransport, IDisposable
{
    private readonly MasterServerService _masterServer;
    private readonly DeviceIdentityService _deviceIdentityService;

    public event Action<ConnectionEnvelope, byte[]?>? FileTransferMessageReceived;

    public MasterFileTransferTransport(MasterServerService masterServer, DeviceIdentityService deviceIdentityService)
    {
        AutomatonDebug.Log("MasterFileTransferTransport: Constructor entry");

        _masterServer = masterServer ?? throw new ArgumentNullException(nameof(masterServer));
        _deviceIdentityService = deviceIdentityService ?? throw new ArgumentNullException(nameof(deviceIdentityService));

        _masterServer.FileTransferMessageReceived += OnFileTransferMessageReceived;

        AutomatonDebug.Log("MasterFileTransferTransport: Constructor exit");
    }

    public string LocalDeviceId => _deviceIdentityService.LoadOrCreate().DeviceId;

    public string LocalDeviceName => _deviceIdentityService.LoadOrCreate().DeviceName;

    public bool IsConnected => true;

    public async Task SendAsync(string type, object body, string targetDeviceId, CancellationToken cancellationToken = default)
    {
        Validate(type, body, targetDeviceId);

        var json = ConnectionMessageSerializer.Serialize(type, LocalDeviceId, body, targetDeviceId);
        await _masterServer.SendMessageToDeviceAsync(targetDeviceId, json);
    }

    public async Task SendBinaryAsync(string type, object body, byte[] payload, string targetDeviceId, CancellationToken cancellationToken = default)
    {
        Validate(type, body, targetDeviceId);

        if (payload == null)
        {
            throw new ArgumentNullException(nameof(payload));
        }

        var json = ConnectionMessageSerializer.Serialize(type, LocalDeviceId, body, targetDeviceId);
        await _masterServer.SendBinaryToDeviceAsync(targetDeviceId, ConnectionBinaryFrame.Combine(json, payload));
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

    private void OnFileTransferMessageReceived(ConnectionEnvelope envelope, byte[]? payload)
    {
        if (envelope == null)
        {
            return;
        }

        FileTransferMessageReceived?.Invoke(envelope, payload);
    }

    public void Dispose()
    {
        _masterServer.FileTransferMessageReceived -= OnFileTransferMessageReceived;
    }
}
