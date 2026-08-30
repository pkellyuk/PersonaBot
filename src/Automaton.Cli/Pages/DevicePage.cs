using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

/// <summary>
/// Devices page (Phase 3): lists the discovered/connected peer devices from the
/// <see cref="DeviceTopologyService"/> and lets the user connect to one — the
/// shell forwards <see cref="ConnectRequested"/> to the app's session handler,
/// which switches the chat to that remote device (same path as the tree).
/// </summary>
internal sealed class DevicePage : ListPageBase
{
    private DeviceTopologyService? _topology;

    public DevicePage()
        : base("devices", "Devices")
    {
    }

    /// <summary>Raised when the user presses the connect key on a device row.</summary>
    public event Action<string, string?>? ConnectRequested;

    public DeviceTopologyService? Topology
    {
        get => _topology;
        set
        {
            _topology = value;
            Refresh();
        }
    }

    protected override Task<List<PageListItem>> BuildItemsAsync()
    {
        var topology = _topology;
        if (topology == null)
        {
            return Task.FromResult<List<PageListItem>>([new PageListItem("Device service not attached yet.")]);
        }

        var devices = topology.Devices;
        if (devices.Count == 0)
        {
            return Task.FromResult<List<PageListItem>>([new PageListItem("No devices discovered.")]);
        }

        var rows = new List<PageListItem>(devices.Count);
        foreach (var device in devices)
        {
            var name = !string.IsNullOrWhiteSpace(device.DeviceName) ? device.DeviceName : Truncate(device.DeviceId, 16);
            var status = device.Status?.ToLowerInvariant() is "online" or "connected" ? "online" : "offline";
            var glyph = status == "online" ? "●" : "○";
            rows.Add(new PageListItem($"{glyph} {name} ({status})", device));
        }

        return Task.FromResult(rows);
    }

    protected override string BuildFooter()
    {
        var hint = "↑/↓ select   c connect   r refresh   Esc back";
        if (SelectedItem?.Tag is not ConnectedDeviceInfo device)
        {
            return hint;
        }

        var details = $"id: {Truncate(device.DeviceId, 24)}";
        if (!string.IsNullOrWhiteSpace(device.Platform))
        {
            details += $" | {device.Platform}";
        }

        if (!string.IsNullOrWhiteSpace(device.Role))
        {
            details += $" | role: {device.Role}";
        }

        if (device.Capabilities is { Length: > 0 })
        {
            details += $" | caps: {string.Join(",", device.Capabilities)}";
        }

        return $"{hint}   — {details}";
    }

    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        if ((args.KeyEvent.Key == (Key)'c' || args.KeyEvent.Key == Key.C) &&
            SelectedItem?.Tag is ConnectedDeviceInfo device)
        {
            args.Handled = true;
            ConnectRequested?.Invoke(device.DeviceId, device.DeviceName);
        }
    }
}
