using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

public sealed class AndroidScreenViewCoordinator : IDisposable, IScreenViewCoordinator
{
    private readonly object _stateLock = new();
    private readonly DeviceIdentityService _deviceIdentityService;
    private readonly ConnectionRuntimeStatusService _connectionRuntimeStatusService;
    private readonly DeviceTopologyService _deviceTopologyService;
    private ISlaveScreenViewTransport? _slaveChatService;

    private bool _isViewingActive;
    private string? _currentTargetDeviceId;

    public event EventHandler<ScreenFrameReceivedEventArgs>? ScreenFrameReceived;

    public AndroidScreenViewCoordinator(
        DeviceIdentityService deviceIdentityService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService,
        DeviceTopologyService deviceTopologyService)
    {
        _deviceIdentityService = deviceIdentityService;
        _connectionRuntimeStatusService = connectionRuntimeStatusService;
        _deviceTopologyService = deviceTopologyService;
    }

    public AndroidScreenViewCoordinator(
        DeviceIdentityService deviceIdentityService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService,
        DeviceTopologyService deviceTopologyService,
        ISlaveScreenViewTransport slaveChatService)
    {
        _deviceIdentityService = deviceIdentityService;
        _connectionRuntimeStatusService = connectionRuntimeStatusService;
        _deviceTopologyService = deviceTopologyService;
        AttachTransport(slaveChatService);
    }

    public void AttachTransport(ISlaveScreenViewTransport slaveChatService)
    {
        if (ReferenceEquals(_slaveChatService, slaveChatService))
        {
            return;
        }

        if (_slaveChatService != null)
        {
            _slaveChatService.ScreenFrameReceived -= OnScreenFrameReceived;
            _slaveChatService.EnvelopeReceived -= OnEnvelopeReceived;
        }

        _slaveChatService = slaveChatService;
        _slaveChatService.ScreenFrameReceived += OnScreenFrameReceived;
        _slaveChatService.EnvelopeReceived += OnEnvelopeReceived;
    }

    private bool TryGetTransport(out ISlaveScreenViewTransport? slaveChatService)
    {
        slaveChatService = _slaveChatService;
        if (slaveChatService != null)
        {
            return true;
        }

        AutomatonDebug.LogError("[AndroidScreenViewCoordinator] Shared slave transport is not attached.");
        return false;
    }

    public void Start()
    {
        _connectionRuntimeStatusService.Update(
            ConnectionMode.Slave,
            ConnectionRuntimeState.Connected,
            "Screen view routing is using the shared slave connection.");
    }

    public Task StopAsync()
    {
        lock (_stateLock)
        {
            _isViewingActive = false;
            _currentTargetDeviceId = null;
        }

        return Task.CompletedTask;
    }

    public async Task SendMessageToDeviceAsync(string deviceId, string json)
    {
        if (!TryGetTransport(out var slaveChatService))
        {
            return;
        }

        if (slaveChatService == null)
        {
            throw new InvalidOperationException("Transport is null after TryGetTransport returned true.");
        }
        
        if (!await slaveChatService.SendMessageAsync(json, TimeSpan.FromSeconds(10)))
        {
            AutomatonDebug.Log($"[AndroidScreenViewCoordinator] SendMessageToDeviceAsync: connection not ready, dropping message to {deviceId}");
        }
    }

    public async Task BroadcastToPeersAsync(string json)
    {
        if (!TryGetTransport(out var slaveChatService))
        {
            return;
        }

        if (slaveChatService == null)
        {
            throw new InvalidOperationException("Transport is null after TryGetTransport returned true.");
        }
        
        await slaveChatService.SendMessageAsync(json, TimeSpan.FromSeconds(10));
    }

    public async Task<bool> RequestScreenViewAsync(string targetDeviceId, int width = 1920, int height = 1080, int compressQuality = 75)
    {
        AutomatonDebug.Log($"[AndroidScreenViewCoordinator] RequestScreenViewAsync: target={targetDeviceId}, {width}x{height} q={compressQuality}");

        try
        {
            if (!TryGetTransport(out var slaveChatService))
            {
                return false;
            }

            if (slaveChatService == null)
            {
                throw new InvalidOperationException("Transport is null after TryGetTransport returned true.");
            }
            
            if (!await slaveChatService.WaitForConnectionAsync(TimeSpan.FromSeconds(10)))
            {
                AutomatonDebug.LogError("[AndroidScreenViewCoordinator] RequestScreenViewAsync: not connected");
                return false;
            }

            lock (_stateLock)
            {
                _currentTargetDeviceId = targetDeviceId;
            }

            var identity = _deviceIdentityService.LoadOrCreate();
            var requestBody = new ScreenViewRequestBody
            {
                Width = width,
                Height = height,
                CompressQuality = compressQuality
            };

            var json = ConnectionMessageSerializer.Serialize(
                ConnectionMessageTypes.ScreenViewRequest,
                identity.DeviceId,
                requestBody,
                targetDeviceId: targetDeviceId);

            if (!await slaveChatService.SendMessageAsync(json, TimeSpan.FromSeconds(10)))
            {
                AutomatonDebug.LogError("[AndroidScreenViewCoordinator] RequestScreenViewAsync: send failed");
                return false;
            }

            AutomatonDebug.Log($"[AndroidScreenViewCoordinator] ScreenViewRequest sent to {targetDeviceId}");
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[AndroidScreenViewCoordinator] RequestScreenViewAsync failed: {ex.Message}");
            return false;
        }
    }

    public async Task StopScreenViewAsync()
    {
        string? targetDeviceId;
        lock (_stateLock)
        {
            targetDeviceId = _currentTargetDeviceId;
            _isViewingActive = false;
        }

        if (string.IsNullOrEmpty(targetDeviceId))
        {
            return;
        }

        try
        {
            if (!TryGetTransport(out var slaveChatService))
            {
                return;
            }

            if (slaveChatService == null)
            {
                throw new InvalidOperationException("Transport is null after TryGetTransport returned true.");
            }
            
            if (!await slaveChatService.WaitForConnectionAsync(TimeSpan.FromSeconds(5)))
            {
                return;
            }

            var identity = _deviceIdentityService.LoadOrCreate();
            var json = ConnectionMessageSerializer.Serialize(
                ConnectionMessageTypes.ScreenViewStop,
                identity.DeviceId,
                new { },
                targetDeviceId: targetDeviceId);

            await slaveChatService.SendMessageAsync(json, TimeSpan.FromSeconds(5));
            AutomatonDebug.Log("[AndroidScreenViewCoordinator] ScreenViewStop sent");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[AndroidScreenViewCoordinator] StopScreenViewAsync failed: {ex.Message}");
        }
    }

    private void OnEnvelopeReceived(object? sender, ConnectionEnvelope envelope)
    {
        switch (envelope.Type)
        {
            case ConnectionMessageTypes.TopologySnapshot:
                var topology = ConnectionMessageSerializer.DeserializeBody<TopologySnapshotBody>(envelope);
                if (topology != null)
                {
                    _deviceTopologyService.UpdateTopology(topology.MasterDeviceId, topology.Devices);
                }
                break;
            case ConnectionMessageTypes.ScreenViewAccept:
                HandleScreenViewAccept(envelope);
                break;
            case ConnectionMessageTypes.ScreenViewReject:
                HandleScreenViewReject(envelope);
                break;
            case ConnectionMessageTypes.Error:
                var error = ConnectionMessageSerializer.DeserializeBody<ErrorBody>(envelope);
                AutomatonDebug.LogError($"[AndroidScreenViewCoordinator] Master error: {error?.Message}");
                break;
        }
    }

    private void OnScreenFrameReceived(object? sender, ScreenFrameReceivedEventArgs e)
    {
        ScreenFrameReceived?.Invoke(this, e);
    }

    private void HandleScreenViewAccept(ConnectionEnvelope envelope)
    {
        var accept = ConnectionMessageSerializer.DeserializeBody<ScreenViewAcceptBody>(envelope);
        if (accept == null)
        {
            AutomatonDebug.LogError("[AndroidScreenViewCoordinator] ScreenViewAccept: null body");
            return;
        }

        AutomatonDebug.Log($"[AndroidScreenViewCoordinator] ScreenViewAccept: {accept.Width}x{accept.Height} {accept.PixelFormat}");

        lock (_stateLock)
        {
            _isViewingActive = true;
        }
    }

    private void HandleScreenViewReject(ConnectionEnvelope envelope)
    {
        var reject = ConnectionMessageSerializer.DeserializeBody<ScreenViewRejectBody>(envelope);
        AutomatonDebug.LogError($"[AndroidScreenViewCoordinator] ScreenViewReject: {reject?.Reason ?? "unknown reason"}");

        lock (_stateLock)
        {
            _isViewingActive = false;
            _currentTargetDeviceId = null;
        }
    }

    public void Dispose()
    {
        if (_slaveChatService != null)
        {
            _slaveChatService.ScreenFrameReceived -= OnScreenFrameReceived;
            _slaveChatService.EnvelopeReceived -= OnEnvelopeReceived;
        }

        _ = StopAsync();
    }
}
