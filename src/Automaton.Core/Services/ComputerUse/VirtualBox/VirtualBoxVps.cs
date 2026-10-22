using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Automaton.Core.Services.ComputerUse.VirtualBox;

/// <summary>
/// The model's own computer: the VirtualBox machine set up in XVPS.md, opened for computer use.
/// Starts it when it is off (in "separate" mode, so Operator can open a window onto it without stopping
/// it), waits for its desktop, and hands back its screen and input.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VirtualBoxVps : IVpsConnector
{
    /// <summary>The machine phase 0 built. A setting in phase 6.</summary>
    public const string DefaultMachineName = "automaton-vps";

    /// <summary>The display the VPS is driven at (XVPS.md §2).</summary>
    public const int ScreenWidth = 1280;
    public const int ScreenHeight = 800;

    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(3);

    public VirtualBoxVps(string machineName = DefaultMachineName)
    {
        if (string.IsNullOrWhiteSpace(machineName))
        {
            throw new ArgumentException("A VirtualBox machine name is required.", nameof(machineName));
        }

        Name = machineName.Trim();
    }

    public string Name { get; }

    public VpsConnection Connect(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.Connect: Entry - '{Name}'");
        if (!File.Exists(VirtualBoxMachine.VBoxManagePath))
        {
            throw new InvalidOperationException($"VirtualBox is not installed (no {VirtualBoxMachine.VBoxManagePath}), so there is no VPS. Use the desktop instead.");
        }

        var state = ReadState();
        if (state.VmState == null)
        {
            throw new InvalidOperationException($"VirtualBox has no machine called '{Name}'. The VPS has not been set up on this computer (see XVPS.md).");
        }

        var started = false;
        if (!string.Equals(state.VmState, "running", StringComparison.OrdinalIgnoreCase))
        {
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.Connect: '{Name}' is {state.VmState}; starting it");
            Run($"startvm \"{Name}\" --type separate");
            started = true;
        }

        WaitForDesktop(started, cancellationToken);

        var machine = new VirtualBoxMachine(Name);
        try
        {
            machine.Connect();
            var connection = new VpsConnection(Name, new VirtualBoxScreen(machine), new VirtualBoxInput(machine), machine);
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.Connect: Exit - '{Name}' ready{(started ? " (started it)" : string.Empty)}");
            return connection;
        }
        catch
        {
            machine.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Waits until the guest is up and its screen has settled at the VPS size. Guest Additions say
    /// "running" (level 2) long before the desktop is drawn, and never report the logged-in level
    /// under Wayland (XVPS.md §0), so the screen itself is the signal: two screenshots alike.
    /// </summary>
    private void WaitForDesktop(bool justStarted, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + StartTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = ReadState();
            if (state.AdditionsRunLevel >= 2)
            {
                break;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"The VPS '{Name}' did not finish starting within {StartTimeout.TotalMinutes:0} minutes.");
            }

            Thread.Sleep(2000);
        }

        // Ask for the VPS size; a no-op when it is already that.
        Run($"controlvm \"{Name}\" setvideomodehint {ScreenWidth} {ScreenHeight} 32", throwOnError: false);
        if (!justStarted)
        {
            return;
        }

        using var machine = new VirtualBoxMachine(Name);
        machine.Connect();
        string? previous = null;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Thread.Sleep(3000);
            try
            {
                var (width, height) = machine.GetScreenSize();
                var hash = Convert.ToHexString(SHA256.HashData(machine.TakeScreenshotPng()));
                if (width == ScreenWidth && height == ScreenHeight && hash == previous)
                {
                    AutomatonDebug.Log($"[VBOX] VirtualBoxVps.WaitForDesktop: '{Name}' desktop settled at {width}x{height}");
                    return;
                }

                previous = hash;
            }
            catch (Exception ex)
            {
                AutomatonDebug.Log($"[VBOX] VirtualBoxVps.WaitForDesktop: screen not ready yet ({ex.Message})");
                previous = null;
            }
        }

        throw new TimeoutException($"The VPS '{Name}' started but its desktop did not settle within {StartTimeout.TotalMinutes:0} minutes.");
    }

    private (string? VmState, int AdditionsRunLevel) ReadState()
    {
        var output = Run($"showvminfo \"{Name}\" --machinereadable", throwOnError: false);
        string? vmState = null;
        var level = 0;
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("VMState=", StringComparison.Ordinal))
            {
                vmState = trimmed["VMState=".Length..].Trim('"');
            }
            else if (trimmed.StartsWith("GuestAdditionsRunLevel=", StringComparison.Ordinal))
            {
                int.TryParse(trimmed["GuestAdditionsRunLevel=".Length..], out level);
            }
        }

        return (vmState, level);
    }

    private static string Run(string arguments, bool throwOnError = true)
    {
        var info = new ProcessStartInfo(VirtualBoxMachine.VBoxManagePath, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not run VBoxManage.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 && throwOnError)
        {
            throw new InvalidOperationException($"VBoxManage {arguments} failed: {error.Trim()}");
        }

        return output;
    }
}
