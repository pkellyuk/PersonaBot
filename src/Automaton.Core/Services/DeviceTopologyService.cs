using Automaton.Core.Models;

namespace Automaton.Core.Services;

public sealed class DeviceTopologyService
{
    private readonly object _lock = new();
    private string? _masterDeviceId;
    private List<ConnectedDeviceInfo> _devices = [];

    public event EventHandler? TopologyChanged;

    public string? MasterDeviceId
    {
        get
        {
            AutomatonDebug.Log("DeviceTopologyService.MasterDeviceId: Get entry");
            lock (_lock)
            {
                var result = _masterDeviceId;
                AutomatonDebug.Log($"DeviceTopologyService.MasterDeviceId: Get exit - result={result}");
                return result;
            }
        }
    }

    public IReadOnlyList<ConnectedDeviceInfo> Devices
    {
        get
        {
            AutomatonDebug.Log("DeviceTopologyService.Devices: Get entry");
            lock (_lock)
            {
                var result = _devices.ToList();
                AutomatonDebug.Log($"DeviceTopologyService.Devices: Get exit - count={result.Count}");
                return result;
            }
        }
    }

    public void UpdateTopology(string masterDeviceId, IEnumerable<ConnectedDeviceInfo> devices)
    {
        if (devices == null)
        {
            throw new ArgumentNullException(nameof(devices));
        }
        
        AutomatonDebug.Log($"DeviceTopologyService.UpdateTopology: Entry - masterDeviceId={masterDeviceId}, deviceCount={devices.Count()}");
        Assertions.AssertNotNullOrEmpty(masterDeviceId, "masterDeviceId");
        Assertions.AssertNotNull(devices, "devices");
        lock (_lock)
        {
            _masterDeviceId = masterDeviceId;
            _devices = devices
                .OrderBy(device => device.Role == "master" ? 0 : 1)
                .ThenBy(device => device.DeviceName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        TopologyChanged?.Invoke(this, EventArgs.Empty);
        AutomatonDebug.Log("DeviceTopologyService.UpdateTopology: Exiting - topology updated");
    }

    public void Clear()
    {
        AutomatonDebug.Log("DeviceTopologyService.Clear: Entry");
        lock (_lock)
        {
            _masterDeviceId = null;
            _devices = [];
        }

        TopologyChanged?.Invoke(this, EventArgs.Empty);
        AutomatonDebug.Log("DeviceTopologyService.Clear: Exiting");
    }
}
