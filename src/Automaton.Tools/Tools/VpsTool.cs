using System.Runtime.Versioning;
using System.Text;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Core.Services.ComputerUse;
using Automaton.Core.Services.ComputerUse.VirtualBox;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

/// <summary>
/// The model's own computer, managed without its screen (XVPS.md §4.3): status, start and stop,
/// snapshots, shell commands and file copies. cu_begin machine=vps is for its screen; this is for
/// everything that does not need one, which is faster and more reliable than typing into a terminal.
/// No permission prompts, like computer use (Operator, 19 Oct 2026).
/// </summary>
[SupportedOSPlatform("windows")]
public class VpsTool : BaseTool<VpsToolParameters>
{
    private const int DefaultTimeoutSeconds = 120;
    private const int MaxTimeoutSeconds = 3600;

    // Big tool results make the model lose track of its own calls (they get compacted away),
    // so long output keeps its start and, mostly, its end - where errors and results usually are.
    private const int MaxOutputChars = 12000;
    private const int MaxErrorChars = 4000;

    private static readonly string[] Actions =
    {
        "status", "start", "stop", "reset", "snapshot", "restore", "delete_snapshot", "run", "copy_to", "copy_from"
    };

    private readonly VirtualBoxVps _vps;
    private readonly ComputerUseSession _session;
    private readonly VpsHandover? _handover;

    /// <param name="handover">Take control / Give back; null where there is no VPS wiring.</param>
    public VpsTool(VirtualBoxVps vps, ComputerUseSession session, VpsHandover? handover = null)
    {
        _handover = handover;
        _vps = vps ?? throw new ArgumentNullException(nameof(vps));
        _session = session ?? throw new ArgumentNullException(nameof(session));

        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["action"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description =
                        "status: whether it is running, and its snapshots. " +
                        "start / stop: power it on (waits for the desktop) or shut it down (force=true pulls the plug). " +
                        "reset: back to the clean snapshot - everything since is lost. " +
                        "snapshot: save it as it is now under name; restore: go back to a named snapshot; delete_snapshot: remove one (not clean). " +
                        "run: a bash command line, returning its output and exit code. " +
                        "copy_to: host_path into guest_path; copy_from: guest_path out to host_path.",
                    Enum = Actions.ToList()
                },
                ["command"] = Property("string", "run: the bash command line, e.g. \"ls -la ~/Downloads\". Nothing can answer a prompt, so pass -y and the like. For root, set as_root=true rather than writing sudo."),
                ["as_root"] = Property("boolean", "run: run as root. Use this instead of sudo, which would wait for a password. Default false."),
                ["cwd"] = Property("string", "run: the folder to run in. Your home folder if omitted."),
                ["timeout_seconds"] = Property("integer", $"run: seconds before the command is killed, 1-{MaxTimeoutSeconds}. Default {DefaultTimeoutSeconds}."),
                ["name"] = Property("string", "snapshot / restore / delete_snapshot: the snapshot's name."),
                ["description"] = Property("string", "snapshot: what state it saves, so you know later which to restore."),
                ["force"] = Property("boolean", "stop: power off at once instead of shutting down cleanly. Default false."),
                ["host_path"] = Property("string", "copy_to / copy_from: full Windows path on this computer, e.g. C:\\Users\\developer\\Downloads\\report.pdf."),
                ["guest_path"] = Property("string", "copy_to / copy_from: full Linux path in the VPS, e.g. /home/automaton/report.pdf."),
                ["folder"] = Property("boolean", "copy_from: guest_path is a folder, copied with everything in it. (copy_to works that out itself.)")
            },
            new List<string> { "action" });
    }

    public override string Id => "vps";

    public override string Description =>
        "Manage your own computer: an Ubuntu 26.04 desktop in a virtual machine on this PC that only you use, " +
        "with your own account and root through as_root. Run commands in it, copy files in and out, take snapshots before risky changes " +
        "and reset it when it is in a mess - it is disposable. It is started for you when an action needs it. " +
        "To see and use its screen, call cu_begin with machine=vps.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(VpsToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log($"VpsTool.ExecuteInternalAsync: Entry - action='{parameters?.Action ?? "null"}'");

        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(context);

        var action = (parameters.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (!Actions.Contains(action))
        {
            throw new ArgumentException($"action must be one of {string.Join(", ", Actions)}, not '{parameters.Action}'.");
        }

        // Schemas are pinned per chat, so an older chat can still call this after it is switched off.
        _vps.RequireOffered();
        _handover?.NoteDrivingChat(context);

        // While Operator has the VPS, nothing may pull it out from under him. Commands and copies do
        // not touch his screen, so they still run.
        if (_vps.OperatorHasControl && action is "stop" or "reset" or "restore" or "snapshot" or "delete_snapshot")
        {
            _handover?.NoteModelWaiting();
            AutomatonDebug.Log($"VpsTool.ExecuteInternalAsync: Exit - refused {action}: Operator has control");
            throw new InvalidOperationException($"Operator has taken control of the VPS, so {action} is not possible now. run and copy still work; otherwise end your turn - you will get a message when he gives it back.");
        }

        var ct = context.CancellationToken;
        var result = await Task.Run(() => action switch
        {
            "status" => Status(),
            "start" => Start(ct),
            "stop" => Stop(parameters.Force, ct),
            "reset" => Restore(VirtualBoxVps.CleanSnapshotName, ct),
            "snapshot" => Snapshot(parameters, ct),
            "restore" => Restore(Required(parameters.Name, "name"), ct),
            "delete_snapshot" => DeleteSnapshot(Required(parameters.Name, "name"), ct),
            "run" => RunCommand(parameters, ct),
            "copy_to" => CopyTo(parameters, ct),
            "copy_from" => CopyFrom(parameters, ct),
            _ => throw new ArgumentException($"Unknown action '{action}'.")
        }, ct);

        result.Metadata["action"] = action;

        AutomatonDebug.Log($"VpsTool.ExecuteInternalAsync: Exit - {action}: {result.Title}");
        return result;
    }

    private ToolResult Status()
    {
        var status = _vps.GetStatus();
        var lines = new List<string>
        {
            // VirtualBox's change time moves with every pause, snapshots included, so it is only
            // shown for an off machine, where it does mean "off since".
            $"The VPS '{status.Name}' is {Describe(status.State)}{(!status.IsRunning && status.StateSinceUtc is { } since ? $" (since {since.ToLocalTime():dd MMM HH:mm})" : string.Empty)}."
        };

        if (status.IsRunning)
        {
            lines.Add(status.AdditionsRunLevel >= 2 ? "Its guest services are up: run and copy work." : "Its guest services are not up yet: it is still starting.");
        }

        lines.Add(_vps.OperatorHasControl
            ? "Operator has taken control of it: you can look, but your mouse and keyboard there are refused until he gives it back."
            : _session.IsOnVps ? "You have its screen now (cu_begin machine=vps)." : "Nobody is using its screen.");
        lines.Add(status.Snapshots.Count == 0 ? "No snapshots." : "Snapshots (* = the one it was last restored to or saved as):");
        foreach (var snapshot in status.Snapshots)
        {
            lines.Add($"  {snapshot.Name}{(snapshot.IsCurrent ? " *" : string.Empty)}{(string.IsNullOrWhiteSpace(snapshot.Description) ? string.Empty : $" - {snapshot.Description}")}");
        }

        if (!status.CanRunCommands)
        {
            lines.Add($"Its login ({VirtualBoxVps.CredentialsFileName}) is missing on this computer, so run and copy cannot work; the screen still can.");
        }

        return new ToolResult
        {
            Title = $"VPS {Describe(status.State)}",
            Output = string.Join(Environment.NewLine, lines),
            Metadata = new Dictionary<string, object>
            {
                ["state"] = status.State,
                ["snapshots"] = status.Snapshots.Count
            }
        };
    }

    private ToolResult Start(CancellationToken ct)
    {
        var started = _vps.EnsureRunning(ct);
        return new ToolResult
        {
            Title = started ? "VPS started" : "VPS already running",
            Output = started ? "The VPS has started and its desktop is up." : "The VPS was already running."
        };
    }

    private ToolResult Stop(bool force, CancellationToken ct)
    {
        var released = ReleaseScreen("the VPS is being shut down");
        _vps.Stop(force, ct);
        return new ToolResult
        {
            Title = "VPS stopped",
            Output = $"The VPS is off{(force ? " (powered off)" : " (shut down)")}.{released}"
        };
    }

    private ToolResult Restore(string name, CancellationToken ct)
    {
        var released = ReleaseScreen($"the VPS is being restored to '{name}'");
        _vps.RestoreSnapshot(name, ct);
        var reset = string.Equals(name, VirtualBoxVps.CleanSnapshotName, StringComparison.Ordinal);
        return new ToolResult
        {
            Title = reset ? "VPS reset" : $"VPS restored to {name}",
            Output = $"The VPS is back to '{name}' and running again; everything since that snapshot is gone.{released}"
        };
    }

    private ToolResult Snapshot(VpsToolParameters parameters, CancellationToken ct)
    {
        var name = Required(parameters.Name, "name");
        _vps.TakeSnapshot(name, parameters.Description, ct);
        return new ToolResult
        {
            Title = $"VPS snapshot {name}",
            Output = $"Saved the VPS as '{name}'. vps action=restore name={name} brings it back to this state."
        };
    }

    private ToolResult DeleteSnapshot(string name, CancellationToken ct)
    {
        _vps.DeleteSnapshot(name, ct);
        return new ToolResult
        {
            Title = $"VPS snapshot {name} deleted",
            Output = $"Deleted the snapshot '{name}'. The VPS itself is unchanged."
        };
    }

    private ToolResult RunCommand(VpsToolParameters parameters, CancellationToken ct)
    {
        var command = Required(parameters.Command, "command");
        var timeoutSeconds = Math.Clamp(parameters.TimeoutSeconds ?? DefaultTimeoutSeconds, 1, MaxTimeoutSeconds);
        var result = _vps.RunCommand(command, parameters.AsRoot, TimeSpan.FromSeconds(timeoutSeconds), parameters.Cwd, ct);

        var output = new StringBuilder();
        if (result.TimedOut)
        {
            output.AppendLine($"Killed after {timeoutSeconds}s without finishing. Give it a longer timeout_seconds, or run it in the background (nohup ... &) and check on it.");
        }

        if (!string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            output.AppendLine("Output:");
            output.AppendLine(Clip(result.StandardOutput.TrimEnd(), MaxOutputChars));
        }

        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            output.AppendLine("Error output:");
            output.AppendLine(Clip(result.StandardError.TrimEnd(), MaxErrorChars));
        }

        if (string.IsNullOrWhiteSpace(result.StandardOutput) && string.IsNullOrWhiteSpace(result.StandardError) && !result.TimedOut)
        {
            output.AppendLine("(no output)");
        }

        if (!result.TimedOut)
        {
            output.AppendLine($"Exit code: {result.ExitCode}");
        }

        return new ToolResult
        {
            Title = result.TimedOut ? "VPS command timed out" : $"VPS command exit {result.ExitCode}",
            Output = output.ToString().TrimEnd(),
            Metadata = new Dictionary<string, object>
            {
                ["exitCode"] = result.ExitCode,
                ["timedOut"] = result.TimedOut,
                ["asRoot"] = parameters.AsRoot,
                ["seconds"] = Math.Round(result.Elapsed.TotalSeconds, 1)
            }
        };
    }

    private ToolResult CopyTo(VpsToolParameters parameters, CancellationToken ct)
    {
        var host = Required(parameters.HostPath, "host_path");
        var guest = Required(parameters.GuestPath, "guest_path");
        _vps.CopyToGuest(host, guest, ct);
        return new ToolResult
        {
            Title = "Copied into the VPS",
            Output = $"Copied {host} to {guest} in the VPS."
        };
    }

    private ToolResult CopyFrom(VpsToolParameters parameters, CancellationToken ct)
    {
        var guest = Required(parameters.GuestPath, "guest_path");
        var host = Required(parameters.HostPath, "host_path");
        _vps.CopyFromGuest(guest, host, parameters.Folder, ct);
        return new ToolResult
        {
            Title = "Copied out of the VPS",
            Output = $"Copied {guest} from the VPS to {host}."
        };
    }

    /// <summary>
    /// Ends a computer-use session on the VPS before the machine goes away under it; the session
    /// holds a lock on the running machine, and its next click would fail confusingly.
    /// </summary>
    private string ReleaseScreen(string why)
    {
        if (!_session.IsOnVps)
        {
            return string.Empty;
        }

        AutomatonDebug.Log($"VpsTool.ReleaseScreen: ending the computer-use session on the VPS - {why}");
        _session.End(why);
        return " Your control of its screen ended with it: call cu_begin machine=vps again to carry on.";
    }

    private static string Required(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{name} is required for this action.");
        }

        return value.Trim();
    }

    private static string Describe(string state) => state.ToLowerInvariant() switch
    {
        "running" => "running",
        "poweroff" => "off",
        "aborted" => "off (it was stopped abruptly)",
        "saved" => "off (state saved)",
        "paused" => "paused",
        "starting" => "starting",
        "stopping" => "shutting down",
        _ => state
    };

    private static string Clip(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var head = max / 4;
        var tail = max - head;
        return $"{text[..head]}{Environment.NewLine}... [{text.Length - max} characters cut from the middle] ...{Environment.NewLine}{text[^tail..]}";
    }
}
