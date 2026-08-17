using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;

namespace Automaton.Tools.Tools;

public class HeadlessHostToolParameters
{
    public string? Action { get; set; }

    /// <summary>
    /// The host to kill. Deliberately not called <c>deviceId</c>: BaseTool reserves that
    /// name for routing an <see cref="IRemoteInvokable"/> tool to another device, so a kill
    /// naming its host there would be re-routed at the host instead of reaching the device
    /// that owns the process.
    /// </summary>
    public string? HostDeviceId { get; set; }

    public string? Name { get; set; }
}

/// <summary>
/// Starts, lists and kills headless conversation hosts on the machine this tool runs on.
///
/// Its real purpose is remote: the device tree already carries a generic tool-invoke RPC,
/// so asking another device to spawn a host is just invoking this tool there. That is what
/// makes a headless thread possible inside a remote project - the host has to run on the
/// machine that owns the files, or its tools would work against the wrong disk. No new
/// protocol was needed for any of it. See XPSEP.md.
///
/// Only registered by heads that can actually spawn processes, so a device without a
/// supervisor answers with a plain error rather than appearing to support it.
/// </summary>
public class HeadlessHostTool : BaseTool<HeadlessHostToolParameters>, IRemoteInvokable
{
    private readonly IHeadlessHostSupervisor _supervisor;

    public HeadlessHostTool(IHeadlessHostSupervisor supervisor)
    {
        AutomatonDebug.Log("HeadlessHostTool: Constructor entry");

        if (supervisor == null)
        {
            throw new ArgumentNullException(nameof(supervisor));
        }

        _supervisor = supervisor;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["action"] = new() { Type = "string", Description = "One of: spawn, kill, list." },
                ["hostDeviceId"] = new() { Type = "string", Description = "Host to kill. Required for the kill action." },
                ["name"] = new() { Type = "string", Description = "Name of the device asking for the host; the host is named after it." }
            },
            new List<string> { "action" });

        AutomatonDebug.Log("HeadlessHostTool: Constructor exit");
    }

    public override string Id => "headless_host";

    public override string Description =>
        "Starts, lists or kills headless conversation hosts on this device. A host is a separate " +
        "process that runs chats and can be killed outright, losing nothing: conversation state is " +
        "stored centrally, not in the host. Use spawn to get a host device id, kill to stop one.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(
        HeadlessHostToolParameters parameters,
        ToolContext context)
    {
        AutomatonDebug.Log($"HeadlessHostTool.ExecuteInternalAsync: Entry - action={parameters?.Action}");

        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        var action = parameters.Action?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(action))
        {
            throw new InvalidOperationException("An action is required: spawn, kill or list.");
        }

        switch (action)
        {
            case "spawn":
                return await SpawnAsync(parameters, context).ConfigureAwait(false);

            case "kill":
                return Kill(parameters);

            case "list":
                return List();

            default:
                throw new InvalidOperationException($"Unknown action '{action}'. Expected spawn, kill or list.");
        }
    }

    private async Task<ToolResult> SpawnAsync(HeadlessHostToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log("HeadlessHostTool.SpawnAsync: Entry");

        var requester = string.IsNullOrWhiteSpace(parameters.Name) ? Environment.MachineName : parameters.Name.Trim();
        var handle = await _supervisor
            .SpawnAsync(requester, context?.CancellationToken ?? CancellationToken.None)
            .ConfigureAwait(false);

        if (handle == null)
        {
            AutomatonDebug.LogError("HeadlessHostTool.SpawnAsync: Exit - host failed to start");
            throw new InvalidOperationException("The headless host did not start or did not register in time.");
        }

        AutomatonDebug.Log($"HeadlessHostTool.SpawnAsync: Exit - deviceId={handle.DeviceId}");
        return new ToolResult
        {
            Title = $"Started headless host {handle.DeviceName}",
            Output = JsonSerializer.Serialize(new
            {
                deviceId = handle.DeviceId,
                deviceName = handle.DeviceName,
                processId = handle.ProcessId
            }),
            Metadata = new Dictionary<string, object>
            {
                ["deviceId"] = handle.DeviceId,
                ["deviceName"] = handle.DeviceName,
                ["processId"] = handle.ProcessId
            }
        };
    }

    private ToolResult Kill(HeadlessHostToolParameters parameters)
    {
        AutomatonDebug.Log($"HeadlessHostTool.Kill: Entry - deviceId={parameters.HostDeviceId}");

        if (string.IsNullOrWhiteSpace(parameters.HostDeviceId))
        {
            throw new InvalidOperationException("A deviceId is required to kill a host.");
        }

        var killed = _supervisor.Kill(parameters.HostDeviceId.Trim());

        AutomatonDebug.Log($"HeadlessHostTool.Kill: Exit - killed={killed}");
        return new ToolResult
        {
            Title = killed ? "Killed headless host" : "Not a host on this device",
            Output = killed
                ? $"Killed headless host {parameters.HostDeviceId}."
                : $"{parameters.HostDeviceId} is not a headless host spawned by this device, so there is nothing here to kill.",
            Metadata = new Dictionary<string, object>
            {
                ["deviceId"] = parameters.HostDeviceId,
                ["killed"] = killed
            }
        };
    }

    private ToolResult List()
    {
        AutomatonDebug.Log("HeadlessHostTool.List: Entry");

        var hosts = _supervisor.Hosts
            .Select(host => new
            {
                deviceId = host.DeviceId,
                deviceName = host.DeviceName,
                processId = host.ProcessId,
                startedAt = host.StartedAt
            })
            .ToList();

        AutomatonDebug.Log($"HeadlessHostTool.List: Exit - {hosts.Count} host(s)");
        return new ToolResult
        {
            Title = $"{hosts.Count} headless host(s)",
            Output = JsonSerializer.Serialize(hosts),
            Metadata = new Dictionary<string, object>
            {
                ["count"] = hosts.Count
            }
        };
    }
}
