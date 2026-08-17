using System;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Binds threads marked headless to a host process.
///
/// A headless thread is nothing more than a remote conversation whose device happens to
/// live on this machine: GetConversationRoute already routes at session.RemoteDevice, so
/// streaming, tool events, permissions and stop all travel the existing remote path
/// unchanged. What the host buys is that it can be killed outright. See XPSEP.md.
/// </summary>
public partial class MainWindowViewModel
{
    private IHeadlessHostSupervisor? HeadlessHostSupervisor =>
        _serviceProvider?.GetService<IHeadlessHostSupervisor>();

    /// <summary>
    /// Makes sure a headless thread has a live host and that its session points at it.
    /// Spawns one when the thread has no host yet, or when the host it had is gone -
    /// which is the normal case after a kill, and is exactly why the durable fact stored
    /// on the thread is a flag rather than a device id.
    /// </summary>
    private async Task EnsureHeadlessHostAsync(ChatSessionState session, ChatThread thread)
    {
        AutomatonDebug.Log($"[HEADLESS] EnsureHeadlessHostAsync: Entry - thread={thread?.Name}");

        if (session == null)
        {
            AutomatonDebug.LogWarning("[HEADLESS] EnsureHeadlessHostAsync: Exit - session is null");
            return;
        }

        if (thread == null || !thread.IsHeadless)
        {
            AutomatonDebug.Log("[HEADLESS] EnsureHeadlessHostAsync: Exit - thread is not headless");
            return;
        }

        var supervisor = HeadlessHostSupervisor;
        if (supervisor == null)
        {
            // The thread was created on a head that can spawn hosts and is now being
            // opened on one that cannot. Running it locally is the useful fallback.
            AutomatonDebug.LogWarning("[HEADLESS] EnsureHeadlessHostAsync: Exit - no supervisor on this head, running locally");
            AddSystemMessage("This thread is marked headless, but this app cannot spawn host processes. It will run locally.");
            return;
        }

        if (IsHostStillAlive(session, supervisor))
        {
            AutomatonDebug.Log($"[HEADLESS] EnsureHeadlessHostAsync: Exit - host {session.RemoteDevice?.DeviceId} is still alive");
            return;
        }

        var parentName = _serviceProvider?.GetService<DeviceIdentityService>()?.LoadOrCreate().DeviceName
            ?? Environment.MachineName;

        UpdateSessionStatus(session, "Starting headless host...", true);

        var handle = await supervisor.SpawnAsync(parentName).ConfigureAwait(true);
        if (handle == null)
        {
            AutomatonDebug.LogError("[HEADLESS] EnsureHeadlessHostAsync: Exit - host failed to start");
            UpdateSessionStatus(session, "Headless host failed to start.", false);
            AddErrorMessage("The headless host did not start. This thread will run locally until it does.");
            return;
        }

        session.IsRemoteConversation = true;
        session.RemoteDevice = new ConnectedDeviceInfo
        {
            DeviceId = handle.DeviceId,
            DeviceName = handle.DeviceName,
            Platform = "Headless",
            Status = "online"
        };

        UpdateSessionStatus(session, $"Headless host ready: {handle.DeviceName}", false);
        AddSystemMessage($"This thread runs on headless host '{handle.DeviceName}' (pid {handle.ProcessId}). Right-click it in the device tree to kill it.");
        AutomatonDebug.Log($"[HEADLESS] EnsureHeadlessHostAsync: Exit - bound to {handle.DeviceId} (pid {handle.ProcessId})");
    }

    /// <summary>
    /// True when the session is already bound to a host this app still supervises and the
    /// master still lists it. A host that was killed fails both, and gets replaced.
    /// </summary>
    private bool IsHostStillAlive(ChatSessionState session, IHeadlessHostSupervisor supervisor)
    {
        var deviceId = session.RemoteDevice?.DeviceId;
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        if (!supervisor.IsSupervised(deviceId))
        {
            return false;
        }

        var topology = _serviceProvider?.GetService<DeviceTopologyService>();
        if (topology == null)
        {
            // Cannot check the tree, so trust the supervisor: it holds the process id and
            // removes a host from its list the moment it kills one.
            return true;
        }

        return topology.Devices.Any(device => string.Equals(device.DeviceId, deviceId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Ensures a headless thread has its host, given only the project and thread.
    ///
    /// Selecting a thread does not always reach SwitchToProjectThreadAsync - a freshly
    /// created thread can take the menu-selection branch instead - so binding is driven
    /// from the selection event as well, and made idempotent rather than relying on one
    /// particular navigation path being taken.
    /// </summary>
    private async Task EnsureHeadlessHostForThreadAsync(Project project, ChatThread thread)
    {
        AutomatonDebug.Log($"[HEADLESS] EnsureHeadlessHostForThreadAsync: Entry - thread={thread?.Name}, isHeadless={thread?.IsHeadless}");

        if (project == null || thread == null || !thread.IsHeadless)
        {
            AutomatonDebug.Log("[HEADLESS] EnsureHeadlessHostForThreadAsync: Exit - nothing to bind");
            return;
        }

        var sessionKey = GetProjectSessionKey(project, thread);
        var session = GetOrCreateSession(sessionKey, project.FolderPath, thread.StateFilePath, project, thread.Id);
        await EnsureHeadlessHostAsync(session, thread);

        AutomatonDebug.Log("[HEADLESS] EnsureHeadlessHostForThreadAsync: Exit");
    }

    /// <summary>
    /// Whether this device is a host we spawned, and so can actually be killed. Devices we
    /// did not spawn - a phone, another machine - can never be killed from here, and the
    /// menu hides rather than offering something that would not work.
    /// </summary>
    public bool IsSupervisedHost(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        return HeadlessHostSupervisor?.IsSupervised(deviceId) == true;
    }

    /// <summary>Kills a supervised host. Public entry point for the tree's Kill command.</summary>
    public bool KillHeadlessDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        return KillHeadlessHost(deviceId);
    }

    /// <summary>
    /// Kills a supervised host and unbinds any session pointing at it, so the next open
    /// spawns a fresh one instead of routing at a device that is gone.
    /// </summary>
    private bool KillHeadlessHost(string deviceId)
    {
        AutomatonDebug.Log($"[HEADLESS] KillHeadlessHost: Entry - deviceId={deviceId}");

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            AutomatonDebug.LogWarning("[HEADLESS] KillHeadlessHost: Exit - deviceId is empty");
            return false;
        }

        var supervisor = HeadlessHostSupervisor;
        if (supervisor == null)
        {
            AutomatonDebug.LogWarning("[HEADLESS] KillHeadlessHost: Exit - no supervisor on this head");
            return false;
        }

        var killed = supervisor.Kill(deviceId);
        if (!killed)
        {
            AutomatonDebug.LogWarning($"[HEADLESS] KillHeadlessHost: Exit - {deviceId} is not a supervised host");
            return false;
        }

        foreach (var session in _chatSessions.Values)
        {
            if (!string.Equals(session.RemoteDevice?.DeviceId, deviceId, StringComparison.Ordinal))
            {
                continue;
            }

            // Release whatever was waiting on it. The host is already dead, so nothing is
            // coming back, and a turn left mid-flight would sit until its timeout.
            session.UserCancellationRequested = true;
            session.GenerationCancellation?.Cancel();
            session.RemoteDevice = null;
            session.IsRemoteConversation = false;
            UpdateSessionStatus(session, "Headless host was killed.", false);
            AutomatonDebug.LogWarning($"[HEADLESS] KillHeadlessHost: unbound session {session.Key}");
        }

        AutomatonDebug.Log($"[HEADLESS] KillHeadlessHost: Exit - killed {deviceId}");
        return true;
    }
}
