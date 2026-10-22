using System;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.ComputerUse.VirtualBox;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Settings -> VPS (XVPS.md §4.6): whether chats are offered the model's own computer, which
/// VirtualBox machine it is, and the guest login - saved with the rest of Settings. Memory and
/// processors belong to the machine itself: they are read from VirtualBox and changed there with
/// their own Apply button, which only works while the VPS is off.
/// </summary>
public partial class SettingsViewModel
{
    [ObservableProperty]
    private bool _vpsEnabled = true;

    [ObservableProperty]
    private string _vpsMachineName = VpsConfig.DefaultMachineName;

    [ObservableProperty]
    private string _vpsGuestUser = string.Empty;

    [ObservableProperty]
    private string _vpsGuestPassword = string.Empty;

    [ObservableProperty]
    private decimal? _vpsMemoryMb;

    [ObservableProperty]
    private decimal? _vpsCpus;

    [ObservableProperty]
    private string _vpsHardwareStatus = string.Empty;

    [ObservableProperty]
    private bool _isVpsHardwareBusy;

    /// <summary>VirtualBox exists on this computer, so the VPS card has something to show.</summary>
    public bool IsVpsSupported => OperatingSystem.IsWindows();

    public decimal VpsMaxCpus => Environment.ProcessorCount;

    private string _loadedVpsMachineName = VpsConfig.DefaultMachineName;

    /// <summary>Called while the settings load, so the saved values show without marking a change.</summary>
    private SettingsOperationResult LoadVpsSettings()
    {
        return RunSettingsStep("[SETTINGS]->[VPS]->[LOADING]", "Load VPS settings", () =>
        {
            var vps = _config.Vps ?? new VpsConfig();
            VpsEnabled = vps.Enabled;
            VpsMachineName = string.IsNullOrWhiteSpace(vps.MachineName) ? VpsConfig.DefaultMachineName : vps.MachineName;
            VpsGuestUser = vps.GuestUser ?? string.Empty;
            VpsGuestPassword = vps.GuestPassword ?? string.Empty;
            _loadedVpsMachineName = VpsMachineName;
            AutomatonDebug.Log($"[SETTINGS]->[VPS]->[LOADING] enabled={VpsEnabled}, machine='{VpsMachineName}', guest user {(string.IsNullOrWhiteSpace(VpsGuestUser) ? "from the file" : "set")}");
            RefreshVpsHardwareAsync().FireAndForget();
        });
    }

    /// <summary>Called by Save, before the config is written.</summary>
    private void ApplyVpsSettings()
    {
        var vps = _config.Vps ??= new VpsConfig();
        vps.Enabled = VpsEnabled;
        vps.MachineName = string.IsNullOrWhiteSpace(VpsMachineName) ? VpsConfig.DefaultMachineName : VpsMachineName.Trim();
        vps.GuestUser = VpsGuestUser?.Trim() ?? string.Empty;
        vps.GuestPassword = VpsGuestPassword ?? string.Empty;
        AutomatonDebug.Log($"[SETTINGS]->[VPS]->[SAVING] enabled={vps.Enabled}, machine='{vps.MachineName}', guest user {(vps.GuestUser.Length == 0 ? "from the file" : "set")}");

        if (!string.Equals(vps.MachineName, _loadedVpsMachineName, StringComparison.Ordinal))
        {
            AutomatonDebug.Log($"[SETTINGS]->[VPS]->[SAVING] machine changed '{_loadedVpsMachineName}' -> '{vps.MachineName}'; applies after a restart");
            VpsHardwareStatus = "The new machine name applies after Automaton restarts.";
            _loadedVpsMachineName = vps.MachineName;
        }
    }

    partial void OnVpsEnabledChanged(bool value) => MarkSettingsChanged();

    partial void OnVpsMachineNameChanged(string value) => MarkSettingsChanged();

    partial void OnVpsGuestUserChanged(string value) => MarkSettingsChanged();

    partial void OnVpsGuestPasswordChanged(string value) => MarkSettingsChanged();

    /// <summary>Reads the machine's memory and processors from VirtualBox.</summary>
    [RelayCommand]
    private async Task RefreshVpsHardwareAsync()
    {
        AutomatonDebug.Log($"[SETTINGS]->[VPS] RefreshVpsHardwareAsync: Entry - machine '{VpsMachineName}'");
        if (!OperatingSystem.IsWindows())
        {
            VpsHardwareStatus = "The VPS needs VirtualBox on Windows.";
            return;
        }

        var name = VpsMachineName?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            VpsHardwareStatus = "Enter the machine's name first.";
            return;
        }

        IsVpsHardwareBusy = true;
        try
        {
            var (memory, cpus, state) = await Task.Run(() =>
            {
                if (!OperatingSystem.IsWindows())
                {
                    throw new PlatformNotSupportedException("The VPS needs VirtualBox on Windows.");
                }

                return ReadVpsHardware(name);
            });
            VpsMemoryMb = memory;
            VpsCpus = cpus;
            VpsHardwareStatus = $"'{name}' is {DescribeVpsMachineState(state)}: {memory} MB, {cpus} processor(s).";
            AutomatonDebug.Log($"[SETTINGS]->[VPS] RefreshVpsHardwareAsync: Exit - {VpsHardwareStatus}");
        }
        catch (Exception ex)
        {
            VpsHardwareStatus = ex.Message;
            AutomatonDebug.Log($"[SETTINGS]->[VPS] RefreshVpsHardwareAsync: Exit - {ex.Message}");
        }
        finally
        {
            IsVpsHardwareBusy = false;
        }
    }

    /// <summary>Changes the machine's memory and processors on VirtualBox. Only while the VPS is off.</summary>
    [RelayCommand]
    private async Task ApplyVpsHardwareAsync()
    {
        AutomatonDebug.Log($"[SETTINGS]->[VPS] ApplyVpsHardwareAsync: Entry - {VpsMemoryMb} MB, {VpsCpus} CPU(s)");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var name = VpsMachineName?.Trim();
        if (string.IsNullOrWhiteSpace(name) || VpsMemoryMb is not > 0 || VpsCpus is not > 0)
        {
            VpsHardwareStatus = "Enter the machine's name, memory and processors first.";
            return;
        }

        var memory = (int)VpsMemoryMb.Value;
        var cpus = (int)VpsCpus.Value;
        IsVpsHardwareBusy = true;
        try
        {
            await Task.Run(() =>
            {
                if (!OperatingSystem.IsWindows())
                {
                    throw new PlatformNotSupportedException("The VPS needs VirtualBox on Windows.");
                }

                SetVpsHardware(name, memory, cpus);
            });
            VpsHardwareStatus = $"'{name}' now has {memory} MB and {cpus} processor(s), from its next start.";
            AutomatonDebug.Log($"[SETTINGS]->[VPS] ApplyVpsHardwareAsync: Exit - applied");
        }
        catch (Exception ex)
        {
            VpsHardwareStatus = ex.Message;
            AutomatonDebug.Log($"[SETTINGS]->[VPS] ApplyVpsHardwareAsync: Exit - {ex.Message}");
        }
        finally
        {
            IsVpsHardwareBusy = false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static (int Memory, int Cpus, string? State) ReadVpsHardware(string machineName)
    {
        var vps = new VirtualBoxVps(machineName);
        var (memory, cpus) = vps.GetHardware();
        return (memory, cpus, vps.GetState());
    }

    [SupportedOSPlatform("windows")]
    private static void SetVpsHardware(string machineName, int memoryMb, int cpus)
    {
        new VirtualBoxVps(machineName).SetHardware(memoryMb, cpus);
    }

    private static string DescribeVpsMachineState(string? state) => (state ?? string.Empty).ToLowerInvariant() switch
    {
        "running" => "running (stop it to change these)",
        "poweroff" or "aborted" => "off",
        "saved" => "off with its state saved (start and stop it to change these)",
        _ => state ?? "unknown"
    };
}
