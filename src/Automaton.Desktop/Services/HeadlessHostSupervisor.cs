using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.Core.Interfaces;
using Automaton.UI.Services;

namespace Automaton.Desktop.Services;

/// <summary>
/// Spawns headless conversation hosts as child processes and kills them outright.
///
/// The point of a host is that it is disposable: conversation state lives in the shared
/// store keyed by state id, never in the host's memory, so killing one mid-turn loses
/// nothing that was not already persisted. That is what makes a hard kill safe, and a hard
/// kill is what makes Stop unconditional. See XPSEP.md.
/// </summary>
public sealed class HeadlessHostSupervisor : IHeadlessHostSupervisor, IDisposable
{
    private const string HostExecutableName = "Automaton.Headless.exe";
    private static readonly TimeSpan RegistrationTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RegistrationPollInterval = TimeSpan.FromMilliseconds(250);

    private readonly DeviceTopologyService _deviceTopologyService;
    private readonly object _lock = new();
    private readonly Dictionary<string, HeadlessHostHandle> _hosts = new(StringComparer.Ordinal);

    public HeadlessHostSupervisor(DeviceTopologyService deviceTopologyService)
    {
        AutomatonDebug.Log("HeadlessHostSupervisor: Constructor entry");

        if (deviceTopologyService == null)
        {
            throw new ArgumentNullException(nameof(deviceTopologyService));
        }

        _deviceTopologyService = deviceTopologyService;
        AutomatonDebug.Log("HeadlessHostSupervisor: Constructor exit");
    }

    public IReadOnlyList<HeadlessHostHandle> Hosts
    {
        get
        {
            lock (_lock)
            {
                return _hosts.Values.ToList();
            }
        }
    }

    public bool IsSupervised(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        lock (_lock)
        {
            return _hosts.ContainsKey(deviceId);
        }
    }

    public async Task<HeadlessHostHandle?> SpawnAsync(string parentDeviceName, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"HeadlessHostSupervisor.SpawnAsync: Entry - parentDeviceName={parentDeviceName}");

        var executablePath = ResolveHostExecutablePath();
        if (executablePath == null)
        {
            AutomatonDebug.LogError($"HeadlessHostSupervisor.SpawnAsync: Exit - could not find {HostExecutableName}");
            return null;
        }

        // A fresh id per host: reusing one would let a killed host's identity collide with
        // its replacement while the master still believes the old socket is alive.
        var deviceId = $"{DeviceIdentityService.HeadlessHostIdPrefix}{Guid.NewGuid():N}";
        var deviceName = BuildHostName(parentDeviceName);

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        startInfo.Environment[DeviceIdentityService.DeviceIdOverrideVariable] = deviceId;
        startInfo.Environment[DeviceIdentityService.DeviceNameOverrideVariable] = deviceName;
        startInfo.Environment[ConnectionConfigService.ConnectionModeOverrideVariable] = "Slave";

        Process process;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"HeadlessHostSupervisor.SpawnAsync: Exit - failed to start host: {ex.Message}");
            return null;
        }

        // A host dies with the desktop however the desktop dies. Kill covers a clean close;
        // the job object covers Task Manager and crashes.
        ChildProcessJob.Shared.TryAssign(process);

        // Draining the pipes matters: a host that fills its stdout buffer blocks forever,
        // which would look exactly like the wedge this whole design exists to remove.
        DrainAsync(process.StandardOutput, deviceName, isError: false);
        DrainAsync(process.StandardError, deviceName, isError: true);

        AutomatonDebug.Log($"HeadlessHostSupervisor.SpawnAsync: started pid={process.Id}, deviceId={deviceId}, deviceName={deviceName}");

        var handle = new HeadlessHostHandle
        {
            DeviceId = deviceId,
            DeviceName = deviceName,
            ProcessId = process.Id
        };

        lock (_lock)
        {
            _hosts[deviceId] = handle;
        }

        var registered = await WaitForRegistrationAsync(process, deviceId, cancellationToken).ConfigureAwait(false);
        if (!registered)
        {
            AutomatonDebug.LogError($"HeadlessHostSupervisor.SpawnAsync: Exit - host {deviceId} did not register, killing it");
            Kill(deviceId);
            return null;
        }

        AutomatonDebug.Log($"HeadlessHostSupervisor.SpawnAsync: Exit - host {deviceId} registered");
        return handle;
    }

    public bool Kill(string deviceId)
    {
        AutomatonDebug.Log($"HeadlessHostSupervisor.Kill: Entry - deviceId={deviceId}");

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            AutomatonDebug.LogWarning("HeadlessHostSupervisor.Kill: Exit - deviceId is empty");
            return false;
        }

        HeadlessHostHandle? handle;
        lock (_lock)
        {
            if (!_hosts.Remove(deviceId, out handle))
            {
                AutomatonDebug.LogWarning($"HeadlessHostSupervisor.Kill: Exit - {deviceId} is not a supervised host");
                return false;
            }
        }

        try
        {
            using var process = Process.GetProcessById(handle!.ProcessId);
            process.Kill(entireProcessTree: true);
            AutomatonDebug.LogWarning($"HeadlessHostSupervisor.Kill: killed pid={handle.ProcessId} deviceId={deviceId}");
        }
        catch (ArgumentException)
        {
            // Already gone. The caller wanted it dead and it is dead.
            AutomatonDebug.Log($"HeadlessHostSupervisor.Kill: pid={handle!.ProcessId} had already exited");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"HeadlessHostSupervisor.Kill: failed to kill pid={handle!.ProcessId}: {ex.Message}");
        }

        AutomatonDebug.Log($"HeadlessHostSupervisor.Kill: Exit - deviceId={deviceId}");
        return true;
    }

    public void KillAll()
    {
        AutomatonDebug.Log("HeadlessHostSupervisor.KillAll: Entry");

        List<string> ids;
        lock (_lock)
        {
            ids = _hosts.Keys.ToList();
        }

        foreach (var id in ids)
        {
            Kill(id);
        }

        AutomatonDebug.Log($"HeadlessHostSupervisor.KillAll: Exit - killed {ids.Count} host(s)");
    }

    /// <summary>
    /// Waits for the host to show up in the topology the master broadcasts. Gives up early
    /// if the process dies, so a host that fails at startup surfaces as a failure rather
    /// than a thirty second stall.
    /// </summary>
    private async Task<bool> WaitForRegistrationAsync(Process process, string deviceId, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"HeadlessHostSupervisor.WaitForRegistrationAsync: Entry - deviceId={deviceId}");

        var deadline = DateTimeOffset.UtcNow + RegistrationTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                AutomatonDebug.LogWarning("HeadlessHostSupervisor.WaitForRegistrationAsync: Exit - cancelled");
                return false;
            }

            if (process.HasExited)
            {
                AutomatonDebug.LogError($"HeadlessHostSupervisor.WaitForRegistrationAsync: Exit - host exited with code {process.ExitCode} before registering");
                return false;
            }

            var present = _deviceTopologyService.Devices
                .Any(device => string.Equals(device.DeviceId, deviceId, StringComparison.Ordinal));
            if (present)
            {
                AutomatonDebug.Log("HeadlessHostSupervisor.WaitForRegistrationAsync: Exit - registered");
                return true;
            }

            try
            {
                await Task.Delay(RegistrationPollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        AutomatonDebug.LogError($"HeadlessHostSupervisor.WaitForRegistrationAsync: Exit - timed out after {RegistrationTimeout.TotalSeconds}s");
        return false;
    }

    /// <summary>
    /// Names a host after the device that spawned it plus the time, so the tree shows at a
    /// glance whose host it is and which one is which.
    /// </summary>
    private static string BuildHostName(string parentDeviceName)
    {
        var parent = string.IsNullOrWhiteSpace(parentDeviceName) ? "Device" : parentDeviceName.Trim();
        return $"{parent} {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
    }

    /// <summary>
    /// Finds the host executable next to this app first, then in its sibling build output,
    /// which is where it lives when running from source.
    /// </summary>
    private static string? ResolveHostExecutablePath()
    {
        AutomatonDebug.Log("HeadlessHostSupervisor.ResolveHostExecutablePath: Entry");

        var baseDirectory = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDirectory, HostExecutableName)
        };

        // src/Automaton.Desktop/bin/<config>/<tfm>/ -> src/Automaton.Headless/bin/<config>/net10.0/
        var tfmDirectory = new DirectoryInfo(baseDirectory);
        var configurationDirectory = tfmDirectory.Parent;
        var binDirectory = configurationDirectory?.Parent;
        var projectDirectory = binDirectory?.Parent;
        var srcDirectory = projectDirectory?.Parent;
        if (srcDirectory != null && configurationDirectory != null)
        {
            candidates.Add(Path.Combine(
                srcDirectory.FullName,
                "Automaton.Headless",
                "bin",
                configurationDirectory.Name,
                "net10.0",
                HostExecutableName));
        }

        foreach (var candidate in candidates)
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            // The apphost alone is not a runnable host. A partial copy - exe and configs
            // without the managed assembly - starts and dies immediately inside the CLR,
            // which surfaces only as an obscure exit code, so reject it here instead.
            var managedAssembly = Path.ChangeExtension(candidate, ".dll");
            if (!File.Exists(managedAssembly))
            {
                AutomatonDebug.LogWarning($"HeadlessHostSupervisor.ResolveHostExecutablePath: skipping {candidate} - {Path.GetFileName(managedAssembly)} is missing beside it");
                continue;
            }

            AutomatonDebug.Log($"HeadlessHostSupervisor.ResolveHostExecutablePath: Exit - found {candidate}");
            return candidate;
        }

        AutomatonDebug.LogError($"HeadlessHostSupervisor.ResolveHostExecutablePath: Exit - not found, looked in: {string.Join("; ", candidates)}");
        return null;
    }

    /// <summary>Forwards a host's output to the debug log so a spawned host is not silent.</summary>
    private static void DrainAsync(StreamReader reader, string deviceName, bool isError)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (isError)
                    {
                        AutomatonDebug.LogError($"[host {deviceName}] {line}");
                        continue;
                    }

                    AutomatonDebug.Log($"[host {deviceName}] {line}");
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"HeadlessHostSupervisor: stopped reading output for {deviceName}: {ex.Message}");
            }
        });
    }

    public void Dispose()
    {
        AutomatonDebug.Log("HeadlessHostSupervisor.Dispose: Entry");
        KillAll();
        AutomatonDebug.Log("HeadlessHostSupervisor.Dispose: Exit");
    }
}
