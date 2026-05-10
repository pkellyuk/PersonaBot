using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.AI.Services;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Automaton.Tools.Tools;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

public partial class MainWindowViewModel
{
    private void OnScreenFrameReceived(object? sender, ScreenFrameReceivedEventArgs e)
    {
        AutomatonDebug.Log($"[MainWindowViewModel] OnScreenFrameReceived: jpegData length={e.JpegData.Length}, source={e.SourceDeviceId}");
        _screenViewDisplayService?.ProcessFrame(e.JpegData, e.SourceDeviceId, e.TimestampUtc);
    }

    private void OnScreenBitmapReady(object? sender, ScreenBitmapReadyEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            AutomatonDebug.Log($"[MainWindowViewModel] OnScreenBitmapReady: source={e.SourceDeviceId}, bitmap={e.Bitmap}");
            if (string.IsNullOrWhiteSpace(_activeScreenViewDeviceId) ||
                !string.Equals(e.SourceDeviceId, _activeScreenViewDeviceId, StringComparison.Ordinal))
            {
                AutomatonDebug.Log($"[MainWindowViewModel] Ignoring screen frame from {e.SourceDeviceId}; active source is {_activeScreenViewDeviceId ?? "(none)"}");
                e.Bitmap.Dispose();
                return;
            }

            if (RemoteScreen == null)
            {
                RemoteScreen = new RemoteScreenViewModel { DeviceName = e.SourceDeviceId };
            }

            RemoteScreen.UpdateFrame(e.Bitmap, RemoteScreen.FrameSequence + 1, e.TimestampUtc);
            IsScreenViewingActive = true;
        });
    }

    public async Task RequestScreenViewAsync(ConnectedDeviceInfo device)
    {
        if (_screenViewCoordinator == null)
        {
            AutomatonDebug.LogError("[MainWindowViewModel] RequestScreenViewAsync: ScreenViewCoordinator is null");
            return;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(_activeScreenViewDeviceId) &&
                !string.Equals(_activeScreenViewDeviceId, device.DeviceId, StringComparison.Ordinal))
            {
                await StopScreenViewAsync();
            }

            _activeScreenViewDeviceId = device.DeviceId;
            _screenViewDisplayService?.StartViewing();
            RemoteScreen = new RemoteScreenViewModel { DeviceName = device.DeviceName };
            IsScreenViewingActive = true;

            if (_screenViewCoordinator is AndroidScreenViewCoordinator androidScreenViewCoordinator)
            {
                var started = await androidScreenViewCoordinator.RequestScreenViewAsync(device.DeviceId, width: 0, height: 0, compressQuality: 75);
                if (!started)
                {
                    _screenViewDisplayService?.StopViewing();
                    RemoteScreen?.ClearFrame();
                    IsScreenViewingActive = false;
                    _activeScreenViewDeviceId = null;
                }

                return;
            }

            var requestBody = new ScreenViewRequestBody
            {
                Width = 0,
                Height = 0,
                CompressQuality = 75
            };

            var envelope = ConnectionMessageSerializer.Serialize(
                ConnectionMessageTypes.ScreenViewRequest,
                _localDeviceId ?? string.Empty,
                requestBody,
                targetDeviceId: device.DeviceId);

            await SendEnvelopeToDeviceAsync(device.DeviceId, envelope);
            AutomatonDebug.Log($"[MainWindowViewModel] RequestScreenViewAsync: sent to {device.DeviceName}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] RequestScreenViewAsync error: {ex.Message}");
        }
    }

    public async Task StopScreenViewAsync()
    {
        if (_screenViewCoordinator == null)
        {
            return;
        }

        try
        {
            var stopSentByCoordinator = false;
            if (_screenViewCoordinator is AndroidScreenViewCoordinator androidScreenViewCoordinator)
            {
                await androidScreenViewCoordinator.StopScreenViewAsync();
                stopSentByCoordinator = true;
            }

            if (!stopSentByCoordinator && !string.IsNullOrWhiteSpace(_activeScreenViewDeviceId))
            {
                var envelope = ConnectionMessageSerializer.Serialize(
                    ConnectionMessageTypes.ScreenViewStop,
                    _localDeviceId ?? string.Empty,
                    new { },
                    targetDeviceId: _activeScreenViewDeviceId);

                await SendEnvelopeToDeviceAsync(_activeScreenViewDeviceId, envelope);
            }

            _screenViewDisplayService?.StopViewing();
            RemoteScreen?.ClearFrame();
            IsScreenViewingActive = false;
            _activeScreenViewDeviceId = null;
            AutomatonDebug.Log("[MainWindowViewModel] StopScreenViewAsync");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MainWindowViewModel] StopScreenViewAsync error: {ex.Message}");
        }
    }

    public Task SendScreenPointerInputAsync(int x, int y, int buttons)
    {
        if (_screenViewCoordinator == null || string.IsNullOrWhiteSpace(_activeScreenViewDeviceId))
        {
            return Task.CompletedTask;
        }

        var envelope = ConnectionMessageSerializer.Serialize(
            ConnectionMessageTypes.ScreenViewInput,
            _localDeviceId ?? string.Empty,
            new ScreenViewInputBody
            {
                Kind = "pointer",
                X = x,
                Y = y,
                Buttons = buttons
            },
            targetDeviceId: _activeScreenViewDeviceId);

        return SendEnvelopeToDeviceAsync(_activeScreenViewDeviceId, envelope);
    }

    public Task SendScreenKeyInputAsync(uint keysym, bool pressed)
    {
        if (_screenViewCoordinator == null || string.IsNullOrWhiteSpace(_activeScreenViewDeviceId) || keysym == 0)
        {
            return Task.CompletedTask;
        }

        var envelope = ConnectionMessageSerializer.Serialize(
            ConnectionMessageTypes.ScreenViewInput,
            _localDeviceId ?? string.Empty,
            new ScreenViewInputBody
            {
                Kind = "key",
                Keysym = keysym,
                Pressed = pressed
            },
            targetDeviceId: _activeScreenViewDeviceId);

        return SendEnvelopeToDeviceAsync(_activeScreenViewDeviceId, envelope);
    }

    private static bool IsRunningOnAndroid()
    {
#if ANDROID
        return true;
#else
        return OperatingSystem.IsAndroid();
#endif
    }

}
