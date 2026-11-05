using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Automaton.Cli.Shell;
using Automaton.Cli.Services;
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
internal sealed class DevicePage : WorkspaceListPage
{
    private DeviceTopologyService? _topology;
    private ConnectionRuntimeStatusService? _runtimeStatus;
    internal RemoteTreeCache? RemoteTrees { get; set; }
    internal Func<CliRemoteThreadTarget, string, CancellationToken, Task<CliRemoteRenameResult>>? RemoteRenameHandler { get; set; }
    internal event Action<string>? RemoteActionNotice;
    internal Func<CliRemoteProjectTarget, CancellationToken, Task<CliRemoteCreatedChat>>? RemoteCreateHandler { get; set; }
    internal event Action<CliRemoteCreatedChat, CancellationToken>? RemoteChatCreated;

    internal void CreateRemoteThread(ProjectsTreeItem node)
    {
        if (node.RemoteDeviceId == null || node.ProjectId == null) return;
        var target = new CliRemoteProjectTarget(node.RemoteDeviceId, node.RemoteDeviceName ?? node.RemoteDeviceId,
            node.ProjectId, node.ProjectName ?? node.ProjectId);
        RequestSelection(target.DeviceId);
        RunAction(async token =>
        {
            var handler = RemoteCreateHandler ?? throw new InvalidOperationException("Remote chat controls are still initializing.");
            if (!await ConfirmDetailsAndWaitAsync("New remote chat",
                $"Device: {target.DeviceName}\nProject: {target.ProjectName}\n\nCreate an empty chat on this device? Its automation starts disabled.", "Create", token)) return;
            SetFooter("Waiting for the selected peer to create the chat. Back stops waiting.");
            try
            {
                var result = await handler(target, token);
                SetFooter($"Peer confirmed new chat: {result.Name}");
                RemoteActionNotice?.Invoke($"Created remote chat {result.Name} in {result.Target.ProjectName} on {result.Target.DeviceName}.");
                RemoteChatCreated?.Invoke(result, token);
            }
            catch (CliPeerActionUncertainException ex) { RemoteActionNotice?.Invoke(ex.Message); throw; }
        });
    }

    internal void RenameRemoteThread(ProjectsTreeItem node)
    {
        if (node.RemoteDeviceId == null || node.ProjectId == null || node.RemoteStateId == null) return;
        var target = new CliRemoteThreadTarget(node.RemoteDeviceId, node.RemoteDeviceName ?? node.RemoteDeviceId,
            node.ProjectId, node.RemoteStateId, node.RemoteStateName ?? node.DisplayName);
        var peerLabel = string.Concat(target.DeviceName.Take(160).Select(character => char.IsControl(character) ? '�' : character));
        RequestSelection(target.DeviceId);
        RunAction(async token =>
        {
            var handler = RemoteRenameHandler ?? throw new InvalidOperationException("Remote chat controls are still initializing.");
            var name = await PromptOnUiAsync("New remote chat name:", token, target.Name);
            if (string.IsNullOrWhiteSpace(name)) return;
            SetFooter($"Waiting for {peerLabel} to confirm. Back stops waiting.");
            try
            {
                var result = await handler(target, name, token);
                SetFooter(result.Changed ? $"Peer confirmed chat name: {result.Name}" : $"Peer already uses that chat name: {result.Name}");
            }
            catch (CliPeerActionUncertainException ex) { RemoteActionNotice?.Invoke(ex.Message); throw; }
        });
    }

    public DevicePage()
        : base("devices", "Devices")
    {
    }

    /// <summary>Raised by Enter or the visible Connect action on an online device.</summary>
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

    /// <summary>
    /// Supplies the connection runtime status so the page can explain *why* no
    /// devices are listed (mode disabled, still connecting, ...) instead of just
    /// saying "No devices discovered."
    /// </summary>
    public ConnectionRuntimeStatusService? RuntimeStatus
    {
        get => _runtimeStatus;
        set
        {
            _runtimeStatus = value;
            Refresh();
        }
    }

    protected override Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
    {
        var topology = _topology;
        if (topology == null)
        {
            return Task.FromResult<List<PageListItem>>([new PageListItem("Device service not attached yet.")]);
        }

        var devices = topology.Devices;
        if (devices.Count == 0)
        {
            return Task.FromResult(BuildEmptyStateRows());
        }

        var rows = new List<PageListItem>(devices.Count);
        foreach (var device in devices)
        {
            var name = ShellTreeModel.ResolveDeviceDisplayName(device.DeviceName, device.DeviceId, device.Platform);
            var status = device.Status?.ToLowerInvariant() is "online" or "connected" ? "online" : "offline";
            var glyph = status == "online" ? "●" : "○";
            rows.Add(new PageListItem($"{glyph} {name} ({status})", device, device.DeviceId));
        }

        return Task.FromResult(rows);
    }

    /// <summary>
    /// Builds the informative "no devices" state: the connection mode/state/message
    /// from <see cref="RuntimeStatus"/>, plus a hint on how to enable connections.
    /// </summary>
    private List<PageListItem> BuildEmptyStateRows()
    {
        var rows = new List<PageListItem>();
        var status = _runtimeStatus?.Current;

        if (status != null)
        {
            rows.Add(new PageListItem($"Connection mode: {status.Mode} ({status.State})"));
            if (!string.IsNullOrWhiteSpace(status.Message))
            {
                rows.Add(new PageListItem($"  {status.Message}"));
            }

            rows.Add(new PageListItem(""));
        }

        if (status is not { Mode: ConnectionMode.Master or ConnectionMode.Slave })
        {
            rows.Add(new PageListItem("Remote devices are disabled. Enable them with:"));
            rows.Add(new PageListItem("  /connection master|slave     (then /connection key <shared-key>)"));
            rows.Add(new PageListItem("  or edit the Remote Connection section in Settings."));
        }
        else
        {
            rows.Add(new PageListItem("Waiting for peers. The tree updates automatically; Refresh updates this list."));
        }

        return rows;
    }

    protected override string BuildFooter()
    {
        var hint = "Enter connects. Actions > Details shows device information.";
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
        if ((args.KeyEvent.Key is (Key)'v' or Key.V) && SelectedItem?.Tag is ConnectedDeviceInfo selected)
        {
            args.Handled = true;
            ShowDeviceDetails(selected.DeviceId);
        }
        else if ((args.KeyEvent.Key is Key.Enter or (Key)'c' or Key.C) &&
            SelectedItem?.Tag is ConnectedDeviceInfo device)
        {
            args.Handled = true;
            var current = _topology?.Devices.FirstOrDefault(item => item.DeviceId == device.DeviceId);
            if (current?.Status?.ToLowerInvariant() is "online" or "connected")
                ConnectRequested?.Invoke(current.DeviceId, current.DeviceName);
            else SetFooter("Device is offline or no longer advertised. Refresh to update the list.");
        }
    }

    internal void ShowDeviceDetails(string deviceId)
    {
        var device = _topology?.Devices.FirstOrDefault(item => item.DeviceId == deviceId);
        static string Display(string? value) => string.IsNullOrWhiteSpace(value) ? "Unknown"
            : new string(value.Take(2048).Select(character => char.IsControl(character) ? ' ' : character).ToArray());
        var tree = RemoteTrees?.GetSummary(deviceId);
        var text = $"Device: {Display(device?.DeviceName)}\nId: {Display(deviceId)}\n" +
            $"Status: {(device == null ? "No longer advertised" : Display(device.Status))}\n" +
            $"Platform: {Display(device?.Platform)}\nRole: {Display(device?.Role)}\n\n" +
            $"Capabilities:\n{(device?.Capabilities is { Length: > 0 } caps ? string.Join("\n", caps.Take(64).Select(cap => "  • " + Display(cap))) + (caps.Length > 64 ? "\n  … additional capabilities omitted" : "") : "  None advertised")}\n\n" +
            (tree == null ? "Cached tree: not received." : $"Cached tree: {tree.Projects} projects, {tree.Chats} chats\nTree revision: {tree.Revision}") +
            (RemoteTrees?.GetNotice(deviceId) is { } notice ? "\n\n" + notice : "\n\nTree totals reflect the latest accepted snapshot.");
        ShowDetailsOnUi("Device details", text, PageToken);
    }
}
