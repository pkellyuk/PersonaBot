using Automaton.Core.Models;
using Automaton.Core.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

public partial class DeviceSessionViewModel : ViewModelBase
{
    private readonly RemoteSessionService _remoteSessionService;

    [ObservableProperty]
    private string _deviceId = string.Empty;

    [ObservableProperty]
    private string _deviceName = string.Empty;

    [ObservableProperty]
    private string _status = "Select a device to begin.";

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<RemoteDeviceSessionMessage> _messages = Array.Empty<RemoteDeviceSessionMessage>();

    public bool HasDeviceSelection => !string.IsNullOrWhiteSpace(DeviceId);

    public DeviceSessionViewModel(RemoteSessionService remoteSessionService)
    {
        _remoteSessionService = remoteSessionService;
        _remoteSessionService.SessionsChanged += OnSessionsChanged;
    }

    public void SelectDevice(ConnectedDeviceInfo device)
    {
        DeviceId = device.DeviceId;
        DeviceName = device.DeviceName;
        Status = $"Connected via master to {device.DeviceName} ({device.Role})";
        _remoteSessionService.OpenSession(device.DeviceId, device.DeviceName);
        OnPropertyChanged(nameof(HasDeviceSelection));
        ReloadMessages();
    }

    public void ExecuteRemoteCommand(string commandText)
    {
        if (string.IsNullOrWhiteSpace(DeviceId) || string.IsNullOrWhiteSpace(commandText))
        {
            return;
        }

        ExecuteRemoteCommandAsync(commandText).FireAndForget();
    }

    private async Task ExecuteRemoteCommandAsync(string commandText)
    {
        try
        {
            await _remoteSessionService.QueryAsync(
                DeviceId,
                DeviceName,
                commandText,
                recordInSession: true);
            ReloadMessages();
        }
        catch (Exception ex)
        {
            Status = $"Remote command failed: {ex.Message}";
        }
    }

    private void OnSessionsChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(ReloadMessages);
    }

    private void ReloadMessages()
    {
        if (string.IsNullOrWhiteSpace(DeviceId))
        {
            return;
        }

        var session = _remoteSessionService.GetSessionByRemoteDeviceId(DeviceId);
        Messages = session?.Messages?.ToList() ?? new List<RemoteDeviceSessionMessage>();
    }

    [RelayCommand]
    private void Send()
    {
        if (string.IsNullOrWhiteSpace(DeviceId) || string.IsNullOrWhiteSpace(InputText))
        {
            return;
        }

        _remoteSessionService.SendInput(DeviceId, InputText);
        InputText = string.Empty;
        ReloadMessages();
    }

    [RelayCommand]
    private void RunQuickAction(string commandText)
    {
        ExecuteRemoteCommand(commandText);
    }
}
