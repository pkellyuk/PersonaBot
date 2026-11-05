using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Styling;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyslogSeverity = Automaton.Core.Services.Syslog.Severity;

namespace Automaton.UI.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private SettingsOperationResult LoadDeviceIdentity()
    {
        return RunSettingsStep("[SETTINGS]->[DEVICE]->[LOADING]", "Load device identity settings", () =>
        {
            DeviceId = _deviceIdentity.DeviceId;
            DeviceName = _deviceIdentity.DeviceName;
            DevicePlatform = _deviceIdentity.Platform;
            OnPropertyChanged(nameof(IsDesktopPlatform));
            OnPropertyChanged(nameof(CanEnableMasterMode));
        });
    }

    private SettingsOperationResult LoadConnectionSettings()
    {
        return RunSettingsStep("[SETTINGS]->[CONNECTION]->[LOADING]", "Load connection settings", () =>
        {
            SelectedConnectionMode = _connectionConfig.Mode;
            SharedKey = _connectionConfig.Auth.SharedKey ?? string.Empty;
            MasterPort = _connectionConfig.Master.ListenPort;
            MasterCertificateThumbprint = _connectionConfig.Master.CertificateThumbprint ?? string.Empty;
            MasterWebUiEnabled = _connectionConfig.Master.WebUiEnabled;
            MasterGuestLinkBase = _connectionConfig.Master.GuestLinkBase ?? string.Empty;
            RefreshWebUiSessionSummary();
            SlaveServer = _connectionConfig.Slave.Server ?? string.Empty;
            SlavePort = _connectionConfig.Slave.Port;
            CheckSettingsResult(RefreshConnectionModeVisibility());
        });
    }

    /// <summary>
    /// Restates how many browsers hold a session, so the revoke button says what
    /// it would actually do.
    /// </summary>
    private void RefreshWebUiSessionSummary()
    {
        if (_webUiSessionService is null)
        {
            WebUiSessionSummary = "Browser sign-in is not available on this device.";
            return;
        }

        try
        {
            var sessions = _webUiSessionService.ListSessions();
            WebUiSessionSummary = sessions.Count switch
            {
                0 => "No browsers are signed in.",
                1 => "1 browser is signed in.",
                _ => $"{sessions.Count} browsers are signed in."
            };
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[SETTINGS] Could not read WebUI sessions: {ex.Message}");
            WebUiSessionSummary = "Could not read signed-in browsers.";
        }
    }

    /// <summary>
    /// Signs every browser out at once. Deliberately not tied to Save: revoking
    /// access is the kind of thing you want to take effect the moment you ask,
    /// not when you next close the settings page.
    /// </summary>
    [RelayCommand]
    private void RevokeWebUiSessions()
    {
        if (_webUiSessionService is null)
        {
            return;
        }

        var revoked = _webUiSessionService.RevokeAll();
        AutomatonDebug.Log($"[SETTINGS] Revoked {revoked} WebUI session(s)");
        RefreshWebUiSessionSummary();
    }

    private SettingsOperationResult RefreshConnectionModeVisibility()
    {
        return RunSettingsStep("[SETTINGS]->[CONNECTION]->[VISIBILITY]", "Refresh connection visibility", () =>
        {
            OnPropertyChanged(nameof(IsSlaveMode));
            OnPropertyChanged(nameof(IsMasterMode));
            OnPropertyChanged(nameof(ShowProviderSettings));
            OnPropertyChanged(nameof(CanEnableMasterMode));
            OnPropertyChanged(nameof(CanGenerateMasterCertificate));
        });
    }

    private SettingsOperationResult LoadConnectionRuntimeStatus()
    {
        return RunSettingsStep("[SETTINGS]->[CONNECTION]->[RUNTIME]->[LOADING]", "Load connection runtime status", () =>
        {
            var status = _connectionRuntimeStatusService.Current;
            ConnectionRuntimeState = status.State.ToString();
            ConnectionRuntimeMessage = status.Message;
            ConnectionRuntimeEndpoint = status.Endpoint ?? string.Empty;
            OnPropertyChanged(nameof(HasConnectionEndpoint));
        });
    }

    private void OnConnectionRuntimeStatusChanged(object? sender, EventArgs e)
    {
        CheckSettingsResult(LoadConnectionRuntimeStatus());
    }
    
    private void OnProviderShareReceived(object? sender, ProviderShareReceivedEventArgs e)
    {
        var message = $"Provider broadcast received from {e.SourceDeviceName}: {e.ProviderKey} - {e.Message}";
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            StatusMessage = message;

            // Refresh from persisted config because RemoteSessionService performs the import.
            if (e.WasImported)
            {
                CheckSettingsResult(RunSettingsStep("[SETTINGS]->[PROVIDERS]->[SHARING]->[LOADING]", "Reload shared provider config", () =>
                    _config = _configService.LoadOrCreateConfig()));
                CheckSettingsResult(LoadProviders());
            }
        });
    }
    

    partial void OnDeviceNameChanged(string value)
    {
        MarkSettingsChanged();
    }

    partial void OnSelectedConnectionModeChanged(ConnectionMode value)
    {
        if (value == ConnectionMode.Master && !CanEnableMasterMode)
        {
            SelectedConnectionMode = ConnectionMode.None;
            _connectionConfig.Mode = ConnectionMode.None;
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[CONNECTION]->[SAVING]", "Save desktop-only connection adjustment", () =>
                _connectionConfigService.Save(_connectionConfig)));
            StatusMessage = "Master mode is only available on desktop. Configuration adjusted.";
            return;
        }

        MarkSettingsChanged();
        CheckSettingsResult(RefreshConnectionModeVisibility());
    }

    partial void OnSharedKeyChanged(string value)
    {
        MarkSettingsChanged();
    }

    partial void OnMasterPortChanged(int value)
    {
        MarkSettingsChanged();
    }

    partial void OnSlaveServerChanged(string value)
    {
        MarkSettingsChanged();
    }

    partial void OnSlavePortChanged(int value)
    {
        MarkSettingsChanged();
    }

    [RelayCommand]
    private async Task GenerateMasterCertificateAsync()
    {
        if (_masterCertificateService == null)
        {
            StatusMessage = "Certificate generation is only available on desktop.";
            return;
        }

        try
        {
            var result = await _masterCertificateService.GenerateAsync();
            MasterCertificateThumbprint = result.Thumbprint;
            _connectionConfig.Master.CertificateThumbprint = string.IsNullOrWhiteSpace(result.Thumbprint)
                ? null
                : result.Thumbprint;
            _connectionConfig.Master.CertificatePath = result.CertificatePath;
            CheckSettingsResult(RunSettingsStep("[SETTINGS]->[CONNECTION]->[CERTIFICATE]->[SAVING]", "Save generated certificate settings", () =>
                _connectionConfigService.Save(_connectionConfig)));
            MarkSettingsChanged();
            StatusMessage = "Master certificate generated.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Certificate generation failed: {ex.Message}";
        }
    }
}

