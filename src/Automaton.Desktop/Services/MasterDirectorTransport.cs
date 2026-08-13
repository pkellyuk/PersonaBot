using System;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Desktop.Services;

/// <summary>
/// Director transport for the device running the master server: remote clients are
/// connected directly to it, so replies go straight down their own socket.
/// </summary>
public sealed class MasterDirectorTransport : IDirectorRemoteTransport, IDisposable
{
    private readonly MasterServerService _masterServer;
    private readonly DeviceIdentityService _deviceIdentityService;

    public event Action<ConnectionEnvelope, byte[]?>? DirectorMessageReceived;

    public MasterDirectorTransport(MasterServerService masterServer, DeviceIdentityService deviceIdentityService)
    {
        AutomatonDebug.Log("MasterDirectorTransport: Constructor entry");

        _masterServer = masterServer ?? throw new ArgumentNullException(nameof(masterServer));
        _deviceIdentityService = deviceIdentityService ?? throw new ArgumentNullException(nameof(deviceIdentityService));

        _masterServer.DirectorMessageReceived += OnDirectorMessageReceived;

        AutomatonDebug.Log("MasterDirectorTransport: Constructor exit");
    }

    public string LocalDeviceId => _deviceIdentityService.LoadOrCreate().DeviceId;

    public bool IsConnected => true;

    public async Task SendAsync(string type, object body, string targetDeviceId, string? replyTo = null)
    {
        AutomatonDebug.Log($"MasterDirectorTransport.SendAsync: Entry - type={type}, target={targetDeviceId}");

        if (string.IsNullOrWhiteSpace(type))
        {
            AutomatonDebug.LogError("MasterDirectorTransport.SendAsync: type is null or empty");
            throw new ArgumentException("Message type must not be null or empty.", nameof(type));
        }

        if (body == null)
        {
            AutomatonDebug.LogError("MasterDirectorTransport.SendAsync: body is null");
            throw new ArgumentNullException(nameof(body));
        }

        if (string.IsNullOrWhiteSpace(targetDeviceId))
        {
            AutomatonDebug.LogError("MasterDirectorTransport.SendAsync: targetDeviceId is null or empty");
            throw new ArgumentException("A director reply must be addressed to a device.", nameof(targetDeviceId));
        }

        var json = ConnectionMessageSerializer.Serialize(type, LocalDeviceId, body, targetDeviceId, replyTo);
        await _masterServer.SendMessageToDeviceAsync(targetDeviceId, json);

        AutomatonDebug.Log("MasterDirectorTransport.SendAsync: Exiting");
    }

    public async Task SendBinaryAsync(string type, object body, byte[] payload, string targetDeviceId, string? replyTo = null)
    {
        AutomatonDebug.Log($"MasterDirectorTransport.SendBinaryAsync: Entry - type={type}, target={targetDeviceId}, payloadBytes={payload?.Length ?? -1}");

        if (string.IsNullOrWhiteSpace(type))
        {
            AutomatonDebug.LogError("MasterDirectorTransport.SendBinaryAsync: type is null or empty");
            throw new ArgumentException("Message type must not be null or empty.", nameof(type));
        }

        if (body == null)
        {
            AutomatonDebug.LogError("MasterDirectorTransport.SendBinaryAsync: body is null");
            throw new ArgumentNullException(nameof(body));
        }

        if (payload == null || payload.Length == 0)
        {
            AutomatonDebug.LogError("MasterDirectorTransport.SendBinaryAsync: payload is null or empty");
            throw new ArgumentException("Payload must not be null or empty.", nameof(payload));
        }

        if (string.IsNullOrWhiteSpace(targetDeviceId))
        {
            AutomatonDebug.LogError("MasterDirectorTransport.SendBinaryAsync: targetDeviceId is null or empty");
            throw new ArgumentException("A director reply must be addressed to a device.", nameof(targetDeviceId));
        }

        var json = ConnectionMessageSerializer.Serialize(type, LocalDeviceId, body, targetDeviceId, replyTo);
        await _masterServer.SendBinaryToDeviceAsync(targetDeviceId, ConnectionBinaryFrame.Combine(json, payload));

        AutomatonDebug.Log("MasterDirectorTransport.SendBinaryAsync: Exiting");
    }

    private void OnDirectorMessageReceived(ConnectionEnvelope envelope, byte[]? payload)
    {
        if (envelope == null)
        {
            AutomatonDebug.LogWarning("MasterDirectorTransport.OnDirectorMessageReceived: envelope is null");
            return;
        }

        DirectorMessageReceived?.Invoke(envelope, payload);
    }

    public void Dispose()
    {
        AutomatonDebug.Log("MasterDirectorTransport.Dispose: Entry");
        _masterServer.DirectorMessageReceived -= OnDirectorMessageReceived;
        AutomatonDebug.Log("MasterDirectorTransport.Dispose: Exit");
    }
}
