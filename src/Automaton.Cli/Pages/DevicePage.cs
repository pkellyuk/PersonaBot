using System.Text;
using Automaton.Core.Services;

namespace Automaton.Cli.Pages;

/// <summary>
/// Devices page: lists the discovered/connected peer devices from the
/// <see cref="DeviceTopologyService"/>. Read-only for now.
/// </summary>
internal sealed class DevicePage : TextPageBase
{
    private DeviceTopologyService? _topology;

    public DevicePage()
        : base("devices", "Devices")
    {
    }

    public DeviceTopologyService? Topology
    {
        get => _topology;
        set
        {
            _topology = value;
            Refresh();
        }
    }

    protected override Task<string> BuildContentAsync()
    {
        var topology = _topology;

        var sb = new StringBuilder();
        sb.AppendLine("Devices");
        sb.AppendLine("=======");

        if (topology == null)
        {
            sb.AppendLine();
            sb.AppendLine("Device service not attached yet.");
            return Task.FromResult(sb.ToString());
        }

        sb.AppendLine();
        sb.AppendLine($"Master: {topology.MasterDeviceId ?? "(none)"}");

        var devices = topology.Devices;
        if (devices.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("No devices discovered.");
            return Task.FromResult(sb.ToString());
        }

        foreach (var device in devices)
        {
            var name = !string.IsNullOrWhiteSpace(device.DeviceName) ? device.DeviceName : Truncate(device.DeviceId, 16);
            sb.AppendLine();
            sb.AppendLine($"• {name}");
            sb.AppendLine($"    id:       {device.DeviceId}");
            sb.AppendLine($"    status:   {device.Status}");
            if (!string.IsNullOrWhiteSpace(device.Platform))
            {
                sb.AppendLine($"    platform: {device.Platform}");
            }

            if (!string.IsNullOrWhiteSpace(device.Role))
            {
                sb.AppendLine($"    role:     {device.Role}");
            }

            if (device.Capabilities is { Length: > 0 })
            {
                sb.AppendLine($"    caps:     {string.Join(", ", device.Capabilities)}");
            }
        }

        return Task.FromResult(sb.ToString());
    }
}
