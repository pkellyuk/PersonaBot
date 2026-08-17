using Automaton.Core.Services;

namespace Automaton.Headless;

/// <summary>
/// Entry point for a headless conversation host. Everything it needs to know - which
/// device it is and which master to join - comes from the environment, so a supervisor can
/// spawn one without writing anything to shared config. See XPSEP.md.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Any(a => string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase)
            || string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase)))
        {
            PrintUsage();
            return 0;
        }

        // A host with no id would load the machine's shared identity, come up as the same
        // device as the desktop, and get its work short-circuited back in-process. That is
        // silent and very confusing, so refuse instead.
        if (!DeviceIdentityService.HasIdentityOverride)
        {
            Console.Error.WriteLine(
                $"{DeviceIdentityService.DeviceIdOverrideVariable} is not set. A headless host must have its own " +
                "device id, or it will register as the same device as the desktop.");
            Console.Error.WriteLine();
            PrintUsage();
            return 2;
        }

        // "Always a slave" has to be enforced, not assumed. Without this the host would
        // inherit the machine's stored role: on a master machine that means no slave
        // target at all, and nothing to connect to. Forcing the override also picks up its
        // default of joining whatever master this machine already uses.
        var requestedMode = Environment.GetEnvironmentVariable(ConnectionConfigService.ConnectionModeOverrideVariable);
        if (!string.IsNullOrWhiteSpace(requestedMode)
            && !string.Equals(requestedMode.Trim(), "Slave", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Ignoring {ConnectionConfigService.ConnectionModeOverrideVariable}={requestedMode}: a headless host is always a slave.");
        }

        Environment.SetEnvironmentVariable(ConnectionConfigService.ConnectionModeOverrideVariable, "Slave");

        using var shutdown = new CancellationTokenSource();

        Console.CancelKeyPress += (_, eventArgs) =>
        {
            // Ctrl+C is the polite path. The expected end of life is a kill, and nothing
            // here depends on this running.
            eventArgs.Cancel = true;
            AutomatonDebug.Log("Program: shutdown signal received");
            shutdown.Cancel();
        };

        HeadlessHost? host = null;
        try
        {
            host = new HeadlessHost();
            Console.WriteLine($"Automaton headless host: {host.DeviceName} ({host.DeviceId})");
            await host.RunAsync(shutdown.Token);
            return 0;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"Program: host failed - {ex}");
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            if (host != null)
            {
                await host.DisposeAsync();
            }
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Automaton headless conversation host.");
        Console.WriteLine();
        Console.WriteLine("Environment:");
        Console.WriteLine($"  {DeviceIdentityService.DeviceIdOverrideVariable}      required - this host's device id");
        Console.WriteLine($"  {DeviceIdentityService.DeviceNameOverrideVariable}    optional - friendly name in the device tree");
        Console.WriteLine($"  {ConnectionConfigService.MasterHostOverrideVariable}     optional - master to join (default: the master this machine already uses)");
        Console.WriteLine($"  {ConnectionConfigService.MasterPortOverrideVariable}     optional - master port");
        Console.WriteLine();
        Console.WriteLine("The host is always a slave; it cannot be configured as a master.");
    }
}
