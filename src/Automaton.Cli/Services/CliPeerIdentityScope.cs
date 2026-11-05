using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>Executable-owned identity lease; never stores or replaces the desktop identity.</summary>
internal sealed class CliPeerIdentityScope : IDisposable
{
    private readonly string? _previousId;
    private readonly string? _previousName;
    internal CliPeerIdentityScope(CliDeviceConnection settings)
    {
        if (settings.Mode != ConnectionMode.Slave || settings.Endpoint == null || string.IsNullOrWhiteSpace(settings.SharedKey))
            throw new ArgumentException("Interactive device connect requires a configured Slave relay and pairing key in CLI Settings. No local chat was opened.");
        _previousId = Environment.GetEnvironmentVariable(DeviceIdentityService.DeviceIdOverrideVariable);
        _previousName = Environment.GetEnvironmentVariable(DeviceIdentityService.DeviceNameOverrideVariable);
        Environment.SetEnvironmentVariable(DeviceIdentityService.DeviceIdOverrideVariable, "cli-client-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable(DeviceIdentityService.DeviceNameOverrideVariable, "Automaton CLI client");
    }
    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DeviceIdentityService.DeviceIdOverrideVariable, _previousId);
        Environment.SetEnvironmentVariable(DeviceIdentityService.DeviceNameOverrideVariable, _previousName);
    }
}
