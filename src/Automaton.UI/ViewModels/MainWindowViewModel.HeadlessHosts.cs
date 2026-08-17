using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.Core.Interfaces;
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
    /// Hosts running on other devices that we asked for, mapped to the device that owns the
    /// process. Runtime only and deliberately so: it is the same reasoning as the thread's
    /// headless flag, in that a host is disposable and losing track of one costs nothing
    /// worse than a thread that runs locally instead.
    /// </summary>
    private readonly Dictionary<string, string> _remoteHostOwners = new(StringComparer.Ordinal);

    /// <summary>Remote thread id to the host currently running it, for this session only.</summary>
    private readonly Dictionary<string, ConnectedDeviceInfo> _remoteHeadlessThreadHosts = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns the device a remote thread should be opened against: its host when it has a
    /// live one, otherwise the owning device itself. A thread whose host has gone simply
    /// opens on the device that owns the files, which is the same graceful degradation a
    /// local headless thread gets.
    /// </summary>
    private async Task<ConnectedDeviceInfo> ResolveRemoteThreadTargetAsync(
        ConnectedDeviceInfo ownerDevice,
        string threadId,
        bool spawnIfMissing)
    {
        AutomatonDebug.Log($"[HEADLESS] ResolveRemoteThreadTargetAsync: Entry - threadId={threadId}, spawnIfMissing={spawnIfMissing}");

        if (ownerDevice == null || string.IsNullOrWhiteSpace(threadId))
        {
            return ownerDevice!;
        }

        if (_remoteHeadlessThreadHosts.TryGetValue(threadId, out var existing) && IsDeviceInTopology(existing.DeviceId))
        {
            AutomatonDebug.Log($"[HEADLESS] ResolveRemoteThreadTargetAsync: Exit - reusing host {existing.DeviceId}");
            return existing;
        }

        if (!spawnIfMissing)
        {
            AutomatonDebug.Log("[HEADLESS] ResolveRemoteThreadTargetAsync: Exit - no host, using the owning device");
            return ownerDevice;
        }

        var host = await SpawnRemoteHeadlessHostAsync(ownerDevice.DeviceId, ownerDevice.DeviceName).ConfigureAwait(true);
        if (host == null)
        {
            AddErrorMessage($"{ownerDevice.DeviceName} could not start a headless host, so this thread will run on the device itself.");
            AutomatonDebug.LogWarning("[HEADLESS] ResolveRemoteThreadTargetAsync: Exit - spawn failed, falling back to the owning device");
            return ownerDevice;
        }

        _remoteHeadlessThreadHosts[threadId] = host;
        AddSystemMessage($"This thread runs on headless host '{host.DeviceName}' on {ownerDevice.DeviceName}. Right-click it in the device tree to kill it.");

        AutomatonDebug.Log($"[HEADLESS] ResolveRemoteThreadTargetAsync: Exit - spawned host {host.DeviceId}");
        return host;
    }

    private bool IsDeviceInTopology(string deviceId)
    {
        var topology = _serviceProvider?.GetService<DeviceTopologyService>();
        if (topology == null)
        {
            return true;
        }

        return topology.Devices.Any(device => string.Equals(device.DeviceId, deviceId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Asks another device to start a host, over the tool-invoke RPC the device tree already
    /// carries. The host runs on that machine, which is the whole point: a thread in a remote
    /// project needs its tools working against that machine's files.
    /// </summary>
    private async Task<ConnectedDeviceInfo?> SpawnRemoteHeadlessHostAsync(
        string ownerDeviceId,
        string ownerDeviceName,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[HEADLESS] SpawnRemoteHeadlessHostAsync: Entry - owner={ownerDeviceId}");

        if (string.IsNullOrWhiteSpace(ownerDeviceId))
        {
            AutomatonDebug.LogWarning("[HEADLESS] SpawnRemoteHeadlessHostAsync: Exit - owner device id is empty");
            return null;
        }

        var remoteSessionService = _serviceProvider?.GetService<RemoteSessionService>();
        if (remoteSessionService == null)
        {
            AutomatonDebug.LogWarning("[HEADLESS] SpawnRemoteHeadlessHostAsync: Exit - no remote session service");
            return null;
        }

        var requester = _serviceProvider?.GetService<DeviceIdentityService>()?.LoadOrCreate().DeviceName
            ?? Environment.MachineName;
        var argsJson = JsonSerializer.Serialize(new { action = "spawn", name = requester });

        ToolInvokeResponseBody response;
        try
        {
            response = await remoteSessionService.InvokeRemoteToolAsync(
                ownerDeviceId,
                "headless_host",
                argsJson,
                TimeSpan.FromSeconds(60),
                cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[HEADLESS] SpawnRemoteHeadlessHostAsync: Exit - invoke failed: {ex.Message}");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(response.Error))
        {
            // The usual cause is a device with no supervisor: it has no headless_host tool,
            // so it says so rather than pretending to support hosts.
            AutomatonDebug.LogError($"[HEADLESS] SpawnRemoteHeadlessHostAsync: Exit - remote error: {response.Error}");
            return null;
        }

        var device = ParseSpawnedHost(response.ResultJson);
        if (device == null)
        {
            AutomatonDebug.LogError("[HEADLESS] SpawnRemoteHeadlessHostAsync: Exit - could not read the host from the response");
            return null;
        }

        _remoteHostOwners[device.DeviceId] = ownerDeviceId;

        AutomatonDebug.Log($"[HEADLESS] SpawnRemoteHeadlessHostAsync: Exit - {device.DeviceId} on {ownerDeviceName}");
        return device;
    }

    /// <summary>
    /// Reads the host out of a remote tool result. The tool's output is a JSON object, but it
    /// arrives wrapped in a serialized ToolResult, so both shapes are tried.
    /// </summary>
    private static ConnectedDeviceInfo? ParseSpawnedHost(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(resultJson);
            var root = document.RootElement;

            if (root.TryGetProperty("Output", out var output) || root.TryGetProperty("output", out output))
            {
                var inner = output.GetString();
                if (!string.IsNullOrWhiteSpace(inner))
                {
                    using var innerDocument = JsonDocument.Parse(inner);
                    return ReadDevice(innerDocument.RootElement);
                }
            }

            return ReadDevice(root);
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogError($"[HEADLESS] ParseSpawnedHost: not valid JSON - {ex.Message}");
            return null;
        }
    }

    private static ConnectedDeviceInfo? ReadDevice(JsonElement element)
    {
        if (!element.TryGetProperty("deviceId", out var deviceId) || deviceId.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var id = deviceId.GetString();
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var name = element.TryGetProperty("deviceName", out var deviceName) && deviceName.ValueKind == JsonValueKind.String
            ? deviceName.GetString()
            : null;

        return new ConnectedDeviceInfo
        {
            DeviceId = id,
            DeviceName = string.IsNullOrWhiteSpace(name) ? id : name,
            Platform = "Headless",
            Status = "online"
        };
    }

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

        if (HeadlessHostSupervisor?.IsSupervised(deviceId) == true)
        {
            return true;
        }

        // A host on another device counts too: we cannot kill its process ourselves, but we
        // know which device can, and that device does a real kill when asked.
        return _remoteHostOwners.ContainsKey(deviceId);
    }

    /// <summary>Kills a supervised host. Public entry point for the tree's Kill command.</summary>
    public bool KillHeadlessDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        if (HeadlessHostSupervisor?.IsSupervised(deviceId) == true)
        {
            return KillHeadlessHost(deviceId);
        }

        if (_remoteHostOwners.TryGetValue(deviceId, out var ownerDeviceId))
        {
            KillRemoteHeadlessHostAsync(deviceId, ownerDeviceId).FireAndForget();
            return true;
        }

        AutomatonDebug.LogWarning($"[HEADLESS] KillHeadlessDevice: {deviceId} is not a host we know how to kill");
        return false;
    }

    /// <summary>
    /// Asks the owning device to kill one of its hosts, then unbinds locally.
    ///
    /// Worth being clear about what is guaranteed here: the kill itself is still a real
    /// process kill, done by the device that holds the process id. Only the request is
    /// cooperative. If the owner is wedged or offline the message never lands, and this
    /// degrades to abandoning the host rather than killing it - which is why a host on this
    /// machine is the stronger option when it is a choice.
    /// </summary>
    private async Task KillRemoteHeadlessHostAsync(string deviceId, string ownerDeviceId)
    {
        AutomatonDebug.Log($"[HEADLESS] KillRemoteHeadlessHostAsync: Entry - deviceId={deviceId}, owner={ownerDeviceId}");

        var remoteSessionService = _serviceProvider?.GetService<RemoteSessionService>();
        if (remoteSessionService == null)
        {
            AutomatonDebug.LogWarning("[HEADLESS] KillRemoteHeadlessHostAsync: Exit - no remote session service");
            return;
        }

        // Unbind first. The host is going away either way, and a session left pointing at it
        // would keep waiting on something that is not coming back.
        UnbindSessionsFromHost(deviceId, "Headless host was killed.");
        _remoteHostOwners.Remove(deviceId);

        try
        {
            // hostDeviceId, not deviceId: BaseTool treats a deviceId argument as a routing
            // target, so naming the host there would send the kill to the host itself
            // instead of to the device that owns its process.
            var argsJson = JsonSerializer.Serialize(new { action = "kill", hostDeviceId = deviceId });
            var response = await remoteSessionService.InvokeRemoteToolAsync(
                ownerDeviceId,
                "headless_host",
                argsJson,
                TimeSpan.FromSeconds(30)).ConfigureAwait(true);

            if (!string.IsNullOrWhiteSpace(response.Error))
            {
                AutomatonDebug.LogError($"[HEADLESS] KillRemoteHeadlessHostAsync: remote error: {response.Error}");
                AddErrorMessage($"Could not reach {ownerDeviceId} to kill the host. It has been abandoned instead: {response.Error}");
                return;
            }

            AutomatonDebug.LogWarning($"[HEADLESS] KillRemoteHeadlessHostAsync: Exit - killed {deviceId} on {ownerDeviceId}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[HEADLESS] KillRemoteHeadlessHostAsync: Exit - invoke failed: {ex.Message}");
            AddErrorMessage($"Could not reach the owning device to kill the host. It has been abandoned instead: {ex.Message}");
        }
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

        UnbindSessionsFromHost(deviceId, "Headless host was killed.");

        AutomatonDebug.Log($"[HEADLESS] KillHeadlessHost: Exit - killed {deviceId}");
        return true;
    }

    /// <summary>
    /// Points every session bound to a dead host back at this device and releases anything
    /// waiting on it. The thread keeps its conversation and simply runs locally from here,
    /// which is why killing a host is safe rather than destructive.
    /// </summary>
    private void UnbindSessionsFromHost(string deviceId, string status)
    {
        foreach (var session in _chatSessions.Values)
        {
            if (!string.Equals(session.RemoteDevice?.DeviceId, deviceId, StringComparison.Ordinal))
            {
                continue;
            }

            // The host is gone, so nothing is coming back; a turn left mid-flight would
            // otherwise sit there until its timeout.
            session.UserCancellationRequested = true;
            session.GenerationCancellation?.Cancel();
            session.RemoteDevice = null;
            session.IsRemoteConversation = false;
            UpdateSessionStatus(session, status, false);
            AutomatonDebug.LogWarning($"[HEADLESS] UnbindSessionsFromHost: unbound session {session.Key}");
        }
    }
}
