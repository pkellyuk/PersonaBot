using System;
using System.Threading.Tasks;
using Automaton.Core.Services;

namespace Automaton.Desktop.Services;

public sealed class ScreenViewCoordinator : IScreenViewCoordinator, IDisposable
{
    private readonly MasterServerService _masterServerService;
    private readonly SlaveConnectionService _slaveConnectionService;

    public event EventHandler<ScreenFrameReceivedEventArgs>? ScreenFrameReceived;

    public ScreenViewCoordinator(
        MasterServerService masterServerService,
        SlaveConnectionService slaveConnectionService)
    {
        _masterServerService = masterServerService;
        _slaveConnectionService = slaveConnectionService;
        _masterServerService.ScreenFrameReceived += OnScreenFrameReceived;
        _slaveConnectionService.ScreenFrameReceived += OnScreenFrameReceived;
    }

    public async Task SendMessageToDeviceAsync(string deviceId, string json)
    {
        await _masterServerService.SendMessageToDeviceAsync(deviceId, json);
        await _slaveConnectionService.SendMessageToDeviceAsync(deviceId, json);
    }

    public async Task BroadcastToPeersAsync(string json)
    {
        await _masterServerService.BroadcastToPeersAsync(json);
        await _slaveConnectionService.BroadcastToPeersAsync(json);
    }

    private void OnScreenFrameReceived(object? sender, ScreenFrameReceivedEventArgs e)
    {
        ScreenFrameReceived?.Invoke(this, e);
    }

    public void Dispose()
    {
        _masterServerService.ScreenFrameReceived -= OnScreenFrameReceived;
        _slaveConnectionService.ScreenFrameReceived -= OnScreenFrameReceived;
    }
}
