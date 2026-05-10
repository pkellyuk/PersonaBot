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
    private bool TryGetSyslogServerPort(out int port)
    {
        var text = SyslogServerPortText?.Trim();
        return int.TryParse(text, out port);
    }

    private SettingsOperationResult ValidateSyslogSettings()
    {
        return RunSettingsStep("[SETTINGS]->[SYSLOG]->[VALIDATING]", "Validate syslog settings", () =>
        {
            if (SyslogEnabled)
            {
                if (string.IsNullOrWhiteSpace(SyslogServerIp))
                {
                    SyslogServerIpError = "Server IP is required when logging is enabled";
                }
                else if (!IsValidIpAddress(SyslogServerIp))
                {
                    SyslogServerIpError = "Invalid IP address format";
                }
                else
                {
                    SyslogServerIpError = null;
                }

                if (!TryGetSyslogServerPort(out var syslogPort))
                {
                    SyslogServerPortError = "Port must be a whole number";
                }
                else if (syslogPort <= 0)
                {
                    SyslogServerPortError = "Port must be greater than 0";
                }
                else if (syslogPort > 65535)
                {
                    SyslogServerPortError = "Port must be less than 65536";
                }
                else
                {
                    SyslogServerPortError = null;
                }
            }
            else
            {
                SyslogServerIpError = null;
                SyslogServerPortError = null;
            }

            OnPropertyChanged(nameof(HasSyslogErrors));
        });
    }

    private SettingsOperationResult LoadSyslogSettings()
    {
        return RunSettingsStep("[SETTINGS]->[SYSLOG]->[LOADING]", "Load syslog settings", () =>
        {
            SyslogEnabled = _appSettings.SyslogEnabled;
            SyslogServerIp = _appSettings.SyslogServerIp ?? string.Empty;
            SyslogServerPortText = _appSettings.SyslogServerPort > 0
                ? _appSettings.SyslogServerPort.ToString()
                : "514";
            SyslogMinimumSeverity = _appSettings.SyslogMinimumSeverity;
            SyslogAsyncLogging = _appSettings.SyslogAsyncLogging;
            SyslogIncludeTimestamp = _appSettings.SyslogIncludeTimestamp;
            SyslogIncludeSeverity = _appSettings.SyslogIncludeSeverity;
            SyslogIncludeHostname = _appSettings.SyslogIncludeHostname;
            SyslogIncludeThreadId = _appSettings.SyslogIncludeThreadId;
            AutomatonDebug.Log($"[SETTINGS]->[SYSLOG]->[LOADING] Loaded syslog settings: ip={SyslogServerIp}, portText={SyslogServerPortText}, enabled={SyslogEnabled}");
        });
    }

    partial void OnSyslogEnabledChanged(bool value)
    {
        MarkSettingsChanged();
        CheckSettingsResult(ValidateSyslogSettings());
    }

    partial void OnSyslogServerIpChanged(string value)
    {
        MarkSettingsChanged();
        CheckSettingsResult(ValidateSyslogSettings());
    }

    partial void OnSyslogServerPortTextChanged(string value)
    {
        MarkSettingsChanged();
        CheckSettingsResult(ValidateSyslogSettings());
    }

    partial void OnSyslogMinimumSeverityChanged(string value)
    {
        MarkSettingsChanged();
    }

    partial void OnSyslogAsyncLoggingChanged(bool value)
    {
        MarkSettingsChanged();
    }

    partial void OnSyslogIncludeTimestampChanged(bool value)
    {
        MarkSettingsChanged();
    }

    partial void OnSyslogIncludeSeverityChanged(bool value)
    {
        MarkSettingsChanged();
    }

    partial void OnSyslogIncludeHostnameChanged(bool value)
    {
        MarkSettingsChanged();
    }

    partial void OnSyslogIncludeThreadIdChanged(bool value)
    {
        MarkSettingsChanged();
    }

    private static bool IsValidIpAddress(string ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress))
            return false;

        // Check for valid IPv4 address
        var parts = ipAddress.Split('.');
        if (parts.Length == 4)
        {
            foreach (var part in parts)
            {
                if (!int.TryParse(part, out int num) || num < 0 || num > 255)
                    return false;
            }
            return true;
        }

        // Check for valid IPv6 address (simplified check)
        if (ipAddress.Contains(':'))
        {
            return System.Net.IPAddress.TryParse(ipAddress, out _);
        }

        return false;
    }
}

