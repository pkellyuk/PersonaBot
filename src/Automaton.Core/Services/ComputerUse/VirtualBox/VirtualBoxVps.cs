using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Automaton.Core.Services.ComputerUse.VirtualBox;

/// <summary>A snapshot of the VPS, as VirtualBox lists it.</summary>
public sealed record VpsSnapshot(string Name, string Description, bool IsCurrent);

/// <summary>What the VPS is doing, for the <c>vps</c> tool's status.</summary>
public sealed record VpsStatus(
    string Name,
    string State,
    DateTime? StateSinceUtc,
    int AdditionsRunLevel,
    IReadOnlyList<VpsSnapshot> Snapshots,
    bool CanRunCommands)
{
    public bool IsRunning => string.Equals(State, "running", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The outcome of a command run inside the VPS.</summary>
public sealed record VpsCommandResult(int ExitCode, string StandardOutput, string StandardError, TimeSpan Elapsed, bool TimedOut);

/// <summary>
/// The model's own computer: the VirtualBox machine set up in XVPS.md. Opens it for computer use
/// (<see cref="Connect"/>), and manages it for the <c>vps</c> tool (XVPS.md §4.3): start, stop,
/// snapshots, commands and file copies. Everything goes through VBoxManage; the screen and input
/// go through COM (<see cref="VirtualBoxMachine"/>).
///
/// Starting, stopping and snapshot changes take one lock, so two chats cannot reset the machine
/// under each other. Commands and copies do not: the guest runs them side by side.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VirtualBoxVps : IVpsConnector
{
    /// <summary>The machine phase 0 built. A setting in phase 6.</summary>
    public const string DefaultMachineName = "automaton-vps";

    /// <summary>The snapshot "reset" goes back to. It cannot be deleted from here.</summary>
    public const string CleanSnapshotName = "clean";

    /// <summary>The display the VPS is driven at (XVPS.md §2).</summary>
    public const int ScreenWidth = 1280;
    public const int ScreenHeight = 800;

    /// <summary>
    /// The guest account's name and password, beside the machine's folder (XVPS.md §0). Read when
    /// needed and never put in a tool result: the password goes to VBoxManage in a temporary file.
    /// </summary>
    public const string CredentialsFileName = "guest-credentials.txt";

    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan CleanShutdownTimeout = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    private readonly Func<Models.VpsConfig?>? _config;

    public VirtualBoxVps(string machineName = DefaultMachineName)
        : this(machineName, null)
    {
    }

    /// <param name="machineName">The VirtualBox machine. Fixed for the life of this object: a new name in Settings applies after a restart.</param>
    /// <param name="config">The live VPS settings - whether it is offered, and the guest login - read each time they matter.</param>
    public VirtualBoxVps(string machineName, Func<Models.VpsConfig?>? config)
    {
        if (string.IsNullOrWhiteSpace(machineName))
        {
            throw new ArgumentException("A VirtualBox machine name is required.", nameof(machineName));
        }

        Name = machineName.Trim();
        _config = config;
    }

    /// <summary>Whether chats may use the VPS (Settings). Always true without settings, as in a test harness.</summary>
    public bool IsOffered
    {
        get
        {
            try
            {
                return _config == null || Models.VpsToolInfo.IsOffered(_config());
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"[VBOX] VirtualBoxVps.IsOffered: could not read the settings ({ex.Message}); treating the VPS as offered");
                return true;
            }
        }
    }

    /// <summary>Refuses plainly when the VPS is switched off in Settings.</summary>
    public void RequireOffered()
    {
        if (!IsOffered)
        {
            throw new InvalidOperationException("The VPS is switched off in Automaton's settings (Settings, VPS). Use the desktop, or ask Operator to switch it on.");
        }
    }

    public string Name { get; }

    // ------------------------------------------------------------------------------------------
    // Operator takes control (XVPS.md §4.4). His mouse and keyboard on the Computer pane's picture go
    // to the guest through a VpsOperatorConsole; while he has it the model's mouse and keyboard on
    // the VPS are refused (screenshots still work), so the two never fight over the pointer.
    // (A VirtualBox window attached to the machine was tried first: it sometimes quit ten seconds
    // after opening, and otherwise showed black on this headless machine - 22 Oct 2026.)
    // ------------------------------------------------------------------------------------------

    private readonly object _operatorGate = new();
    private VpsOperatorConsole? _operatorConsole;
    private volatile bool _operatorHasControl;

    /// <summary>Operator has the VPS: his input comes from the Computer pane and the model's is refused.</summary>
    public bool OperatorHasControl => _operatorHasControl;

    /// <summary>Operator's mouse and keyboard on the VPS while he has control; null otherwise.</summary>
    public VpsOperatorConsole? OperatorConsole
    {
        get
        {
            lock (_operatorGate)
            {
                return _operatorConsole;
            }
        }
    }

    /// <summary>Raised when Operator takes control or gives it back, on whichever thread did it.</summary>
    public event EventHandler? OperatorControlChanged;

    /// <summary>Raised each time the model's input is refused because Operator has control.</summary>
    public event EventHandler? OperatorControlRefusedInput;

    /// <summary>
    /// Gives Operator the VPS's mouse and keyboard through the Computer pane and stops the model's
    /// until he gives it back. Starts the machine first if it is off. A no-op when he already has it.
    /// </summary>
    public void TakeControlForOperator(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.TakeControlForOperator: Entry - '{Name}', already={_operatorHasControl}");
        EnsureRunning(cancellationToken);

        lock (_operatorGate)
        {
            if (_operatorHasControl && _operatorConsole != null)
            {
                AutomatonDebug.Log("[VBOX] VirtualBoxVps.TakeControlForOperator: Exit - Operator already has it");
                return;
            }

            _operatorHasControl = true;
            _operatorConsole = new VpsOperatorConsole(Name);
        }

        RaiseOperatorControlChanged();
        AutomatonDebug.Log("[VBOX] VirtualBoxVps.TakeControlForOperator: Exit - Operator has control");
    }

    /// <summary>
    /// Gives the VPS back to the model: closes Operator's console and puts the screen back to the VPS
    /// size, should anything have changed it. A no-op when he does not have it.
    /// </summary>
    public void ReturnControlFromOperator(string why)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.ReturnControlFromOperator: Entry - '{Name}', why='{why}', had={_operatorHasControl}");
        VpsOperatorConsole? console;
        lock (_operatorGate)
        {
            if (!_operatorHasControl)
            {
                AutomatonDebug.Log("[VBOX] VirtualBoxVps.ReturnControlFromOperator: Exit - Operator did not have it");
                return;
            }

            console = _operatorConsole;
            _operatorConsole = null;
            _operatorHasControl = false;
        }

        console?.Dispose();
        if (string.Equals(GetStateQuietly(), "running", StringComparison.OrdinalIgnoreCase))
        {
            Run(new[] { "controlvm", Name, "setvideomodehint", ScreenWidth.ToString(), ScreenHeight.ToString(), "32" }, TimeSpan.FromMinutes(1), CancellationToken.None);
        }

        RaiseOperatorControlChanged();
        AutomatonDebug.Log("[VBOX] VirtualBoxVps.ReturnControlFromOperator: Exit - the model has the VPS again");
    }

    /// <summary>Called by the guarded input: refuses, and lets the handover know someone is waiting.</summary>
    internal void RefuseInputForOperator(string what)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.RefuseInputForOperator: refused the model's {what} - Operator has control");
        try
        {
            OperatorControlRefusedInput?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[VBOX] VirtualBoxVps.RefuseInputForOperator: a subscriber threw, ignoring: {ex.Message}");
        }

        throw new VpsOperatorControlException();
    }

    private void RaiseOperatorControlChanged()
    {
        try
        {
            OperatorControlChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[VBOX] VirtualBoxVps.RaiseOperatorControlChanged: a subscriber threw, ignoring: {ex.Message}");
        }
    }

    private string? GetStateQuietly()
    {
        try
        {
            return GetState();
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.GetStateQuietly: {ex.Message}");
            return null;
        }
    }

    public VpsConnection Connect(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.Connect: Entry - '{Name}'");
        RequireOffered();

        var started = EnsureRunning(cancellationToken);

        var machine = new VirtualBoxMachine(Name);
        try
        {
            machine.Connect();
            var connection = new VpsConnection(Name, new VirtualBoxScreen(machine), new OperatorGuardedInput(new VirtualBoxInput(machine), this), machine);
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.Connect: Exit - '{Name}' ready{(started ? " (started it)" : string.Empty)}");
            return connection;
        }
        catch
        {
            machine.Dispose();
            throw;
        }
    }

    /// <summary>Starts the VPS when it is not running and waits for its desktop. True when it had to start it.</summary>
    public bool EnsureRunning(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.EnsureRunning: Entry - '{Name}'");
        RequireMachine();

        _lifecycle.Wait(cancellationToken);
        try
        {
            var started = StartIfStopped(cancellationToken);
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.EnsureRunning: Exit - '{Name}' running{(started ? " (started it)" : " (already was)")}");
            return started;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Just the machine's state ("running", "poweroff", "restoring" ...), one VBoxManage call, for
    /// something that asks every few seconds. Null when VirtualBox or the machine is not there.
    /// Throws when VirtualBox could not say - it briefly cannot while it starts the machine - so a
    /// caller can keep what it knew instead of deciding the VPS has gone.
    /// </summary>
    public string? GetState()
    {
        if (!File.Exists(VirtualBoxMachine.VBoxManagePath))
        {
            return null;
        }

        var result = Run(new[] { "showvminfo", Name, "--machinereadable" }, TimeSpan.FromMinutes(1), CancellationToken.None);
        var state = ParseMachineReadable(result.StandardOutput).GetValueOrDefault("VMState");
        if (state != null)
        {
            return state;
        }

        if (result.StandardError.Contains("Could not find a registered machine", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        throw new InvalidOperationException($"VirtualBox did not give the VPS's state (exit {result.ExitCode}): {result.StandardError.Trim()}");
    }

    /// <summary>The VPS's memory (MB) and processor count, as VirtualBox has them.</summary>
    public (int MemoryMb, int Cpus) GetHardware()
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.GetHardware: Entry - '{Name}'");
        RequireMachine();

        var info = ReadMachineInfo();
        int.TryParse(info.GetValueOrDefault("memory"), out var memory);
        int.TryParse(info.GetValueOrDefault("cpus"), out var cpus);

        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.GetHardware: Exit - {memory} MB, {cpus} CPU(s)");
        return (memory, cpus);
    }

    /// <summary>
    /// Changes the VPS's memory and processor count. VirtualBox only allows it while the machine
    /// is off, so this refuses plainly otherwise rather than stopping it behind Operator's back.
    /// </summary>
    public void SetHardware(int memoryMb, int cpus, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.SetHardware: Entry - '{Name}' to {memoryMb} MB, {cpus} CPU(s)");
        if (memoryMb < 1024 || memoryMb > 65536)
        {
            throw new ArgumentOutOfRangeException(nameof(memoryMb), memoryMb, "Memory must be between 1024 and 65536 MB.");
        }

        if (cpus < 1 || cpus > Environment.ProcessorCount)
        {
            throw new ArgumentOutOfRangeException(nameof(cpus), cpus, $"Processors must be between 1 and {Environment.ProcessorCount} (this PC's count).");
        }

        RequireMachine();
        _lifecycle.Wait(cancellationToken);
        try
        {
            var state = ReadMachineInfo().GetValueOrDefault("VMState");
            // Not "saved": a saved machine is off but holds its memory, and VirtualBox will not resize it.
            if (state is not ("poweroff" or "aborted"))
            {
                throw new InvalidOperationException($"The VPS is {state}. Stop it first: VirtualBox only changes memory and processors while it is off.");
            }

            Run(new[] { "modifyvm", Name, "--memory", memoryMb.ToString(), "--cpus", cpus.ToString() }, TimeSpan.FromMinutes(1), cancellationToken)
                .ThrowIfFailed("change the VPS's memory and processors");
        }
        finally
        {
            _lifecycle.Release();
        }

        AutomatonDebug.Log("[VBOX] VirtualBoxVps.SetHardware: Exit - changed");
    }

    /// <summary>
    /// Makes sure TCP <paramref name="hostPort"/> on this PC's loopback reaches
    /// <paramref name="guestPort"/> in the VPS, under <paramref name="ruleName"/> - for a service
    /// in the guest, such as its sound (VpsAudioStream). Added live while the VPS runs, to its
    /// settings while it is off; kept either way. Nothing is done when the rule is already there.
    /// </summary>
    public void EnsureHostForward(string ruleName, int hostPort, int guestPort, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.EnsureHostForward: Entry - '{Name}' rule '{ruleName}', 127.0.0.1:{hostPort} -> guest {guestPort}");
        if (string.IsNullOrWhiteSpace(ruleName) || ruleName.Contains(',') || ruleName.Contains('"'))
        {
            throw new ArgumentException("A rule name without commas or quotes is required.", nameof(ruleName));
        }

        if (hostPort is < 1 or > 65535 || guestPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(hostPort), "Ports must be between 1 and 65535.");
        }

        RequireMachine();
        var info = ReadMachineInfo();
        var rule = $"{ruleName},tcp,127.0.0.1,{hostPort},,{guestPort}";
        var existing = info.Where(kv => kv.Key.StartsWith("Forwarding(", StringComparison.Ordinal)).Select(kv => kv.Value).ToList();
        if (existing.Contains(rule, StringComparer.Ordinal))
        {
            AutomatonDebug.Log("[VBOX] VirtualBoxVps.EnsureHostForward: Exit - already there");
            return;
        }

        // A rule of that name pointing elsewhere is replaced, not left to clash.
        var running = string.Equals(info.GetValueOrDefault("VMState"), "running", StringComparison.OrdinalIgnoreCase);
        if (existing.Any(r => r.StartsWith(ruleName + ",", StringComparison.Ordinal)))
        {
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.EnsureHostForward: replacing the old '{ruleName}' rule");
            Run(running
                    ? new[] { "controlvm", Name, "natpf1", "delete", ruleName }
                    : new[] { "modifyvm", Name, "--natpf1", "delete", ruleName },
                TimeSpan.FromMinutes(1), cancellationToken).ThrowIfFailed($"remove the old '{ruleName}' port forward");
        }

        Run(running
                ? new[] { "controlvm", Name, "natpf1", rule }
                : new[] { "modifyvm", Name, "--natpf1", rule },
            TimeSpan.FromMinutes(1), cancellationToken).ThrowIfFailed($"forward port {hostPort} to the VPS");
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.EnsureHostForward: Exit - added {(running ? "live" : "to the settings")}");
    }

    public VpsStatus GetStatus()
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.GetStatus: Entry - '{Name}'");
        RequireMachine();

        var info = ReadMachineInfo();
        var state = info.GetValueOrDefault("VMState") ?? "unknown";
        DateTime? since = null;
        if (info.TryGetValue("VMStateChangeTime", out var changed)
            && DateTime.TryParse(changed, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
        {
            since = parsed;
        }

        int.TryParse(info.GetValueOrDefault("GuestAdditionsRunLevel"), out var level);
        var status = new VpsStatus(Name, state, since, level, ListSnapshots(), ConfiguredCredentials() != null || File.Exists(CredentialsPath(info)));

        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.GetStatus: Exit - state={status.State}, additions level {status.AdditionsRunLevel}, {status.Snapshots.Count} snapshot(s), credentials {(status.CanRunCommands ? "found" : "missing")}");
        return status;
    }

    /// <summary>
    /// Shuts the VPS down: the ACPI power button first, so Ubuntu closes cleanly, then the power
    /// cord if it is still up after a minute. With <paramref name="force"/>, the power cord at once.
    /// </summary>
    public void Stop(bool force, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.Stop: Entry - '{Name}', force={force}");
        RequireMachine();

        _lifecycle.Wait(cancellationToken);
        try
        {
            StopLocked(force, cancellationToken);
        }
        finally
        {
            _lifecycle.Release();
        }

        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.Stop: Exit - '{Name}' is off");
    }

    /// <summary>
    /// Puts the VPS back to a snapshot and starts it again. Whatever was not in that snapshot is
    /// gone, which is the point: the machine is disposable. The current state is discarded with a
    /// power-off, not shut down, because nothing in it is being kept.
    /// </summary>
    public void RestoreSnapshot(string snapshotName, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.RestoreSnapshot: Entry - '{Name}' to '{snapshotName}'");
        if (string.IsNullOrWhiteSpace(snapshotName))
        {
            throw new ArgumentException("A snapshot name is required.", nameof(snapshotName));
        }

        RequireMachine();
        var wanted = snapshotName.Trim();
        if (!ListSnapshots().Any(s => string.Equals(s.Name, wanted, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"The VPS has no snapshot called '{wanted}'. Its snapshots: {DescribeSnapshotNames()}.");
        }

        _lifecycle.Wait(cancellationToken);
        try
        {
            StopLocked(force: true, cancellationToken);

            // The machine's session lock is let go a moment after it reports powered off, and a
            // restore inside that moment fails with "locked"; a few tries a second apart cover it.
            var restore = Run(new[] { "snapshot", Name, "restore", wanted }, TimeSpan.FromMinutes(5), cancellationToken);
            for (var attempt = 1; attempt < 10 && restore.ExitCode != 0 && restore.StandardError.Contains("lock", StringComparison.OrdinalIgnoreCase); attempt++)
            {
                AutomatonDebug.Log($"[VBOX] VirtualBoxVps.RestoreSnapshot: machine still locked after power-off (try {attempt}); waiting");
                Thread.Sleep(1000);
                restore = Run(new[] { "snapshot", Name, "restore", wanted }, TimeSpan.FromMinutes(5), cancellationToken);
            }

            restore.ThrowIfFailed("restore the snapshot");
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.RestoreSnapshot: '{Name}' restored to '{wanted}'; starting it");
            StartIfStopped(cancellationToken);
        }
        finally
        {
            _lifecycle.Release();
        }

        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.RestoreSnapshot: Exit - '{Name}' running from '{wanted}'");
    }

    /// <summary>Saves the VPS as it is now under a new name. A running VPS is paused for the few seconds it takes.</summary>
    public void TakeSnapshot(string snapshotName, string? description, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.TakeSnapshot: Entry - '{Name}' as '{snapshotName}'");
        if (string.IsNullOrWhiteSpace(snapshotName))
        {
            throw new ArgumentException("A snapshot name is required.", nameof(snapshotName));
        }

        RequireMachine();
        var wanted = snapshotName.Trim();

        // VirtualBox allows two snapshots of one name, but then "restore" by name picks one of
        // them silently, so names are kept unique here.
        if (ListSnapshots().Any(s => string.Equals(s.Name, wanted, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"The VPS already has a snapshot called '{wanted}'. Pick another name, or delete that one first.");
        }

        _lifecycle.Wait(cancellationToken);
        try
        {
            var arguments = new List<string> { "snapshot", Name, "take", wanted };
            if (!string.IsNullOrWhiteSpace(description))
            {
                arguments.Add($"--description={description.Trim()}");
            }

            // Not --live: a live snapshot of this machine hung in RUNNING_LS with nothing saved,
            // and would not even power off (22 Oct 2026). The ordinary kind pauses the VM while it
            // saves - about 6 s - and works.
            Run(arguments, TimeSpan.FromMinutes(10), cancellationToken).ThrowIfFailed("take the snapshot");
        }
        finally
        {
            _lifecycle.Release();
        }

        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.TakeSnapshot: Exit - '{Name}' saved as '{wanted}'");
    }

    /// <summary>Deletes a snapshot the model took. <see cref="CleanSnapshotName"/> is refused.</summary>
    public void DeleteSnapshot(string snapshotName, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.DeleteSnapshot: Entry - '{Name}' snapshot '{snapshotName}'");
        if (string.IsNullOrWhiteSpace(snapshotName))
        {
            throw new ArgumentException("A snapshot name is required.", nameof(snapshotName));
        }

        RequireMachine();
        var wanted = snapshotName.Trim();
        if (string.Equals(wanted, CleanSnapshotName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"'{CleanSnapshotName}' is the snapshot reset goes back to, so it cannot be deleted from here.");
        }

        if (!ListSnapshots().Any(s => string.Equals(s.Name, wanted, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"The VPS has no snapshot called '{wanted}'. Its snapshots: {DescribeSnapshotNames()}.");
        }

        _lifecycle.Wait(cancellationToken);
        try
        {
            Run(new[] { "snapshot", Name, "delete", wanted }, TimeSpan.FromMinutes(10), cancellationToken).ThrowIfFailed("delete the snapshot");
        }
        finally
        {
            _lifecycle.Release();
        }

        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.DeleteSnapshot: Exit - '{wanted}' deleted");
    }

    /// <summary>
    /// Runs a bash command line in the guest as its user, or as root through sudo, and returns what
    /// it printed. Starts the VPS first if it is off.
    /// </summary>
    public VpsCommandResult RunCommand(string command, bool asRoot, TimeSpan timeout, string? workingDirectory, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.RunCommand: Entry - '{Name}', asRoot={asRoot}, timeout {timeout.TotalSeconds:0}s, cwd='{workingDirectory ?? "(home)"}', command='{command}'");
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new ArgumentException("A command is required.", nameof(command));
        }

        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must be positive.");
        }

        EnsureRunning(cancellationToken);
        var credentials = ReadCredentials();

        using var passwordFile = new PasswordFile(credentials.Password);
        var arguments = new List<string>
        {
            "guestcontrol", Name, "run",
            $"--username={credentials.User}",
            $"--passwordfile={passwordFile.Path}",
            // With --exe, the arguments after -- are argv[1] onwards; VBoxManage sets argv[0] itself.
            "--exe=/bin/bash",
            "--wait-stdout", "--wait-stderr",
            $"--timeout={(long)timeout.TotalMilliseconds}"
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            arguments.Add($"--cwd={workingDirectory.Trim()}");
        }

        // The command runs in a child bash, so its own "exit" cannot skip the status line after it.
        // VBoxManage's exit code cannot carry the guest's (it reports 32 + status, but 126 for
        // anything from about 94 up and 18 for a kill), so the guest reports it on stderr instead.
        string script;
        if (asRoot)
        {
            // sudo reads the password from stdin (-S), which guestcontrol cannot supply, so the
            // guest shell pipes it in from an environment variable. It never reaches the model:
            // -p '' keeps sudo's prompt out of the output, and sudo's env_reset keeps the variable
            // from the command it runs. The pipeline's status is sudo's, so the command's.
            arguments.Add($"--putenv=AUTOMATON_SUDO_PASSWORD={credentials.Password}");
            script = "printf '%s\\n' \"$AUTOMATON_SUDO_PASSWORD\" | sudo -S -p '' -- bash -c \"$1\"";
        }
        else
        {
            script = "bash -c \"$1\"";
        }

        script += $"; s=$?; printf '\\n{ExitStatusMarker}%d]\\n' \"$s\" >&2; exit 0";
        arguments.AddRange(new[] { "--", "-c", script, "automaton", command });

        // The host waits a little longer than the guest's own timeout, so the guest's verdict wins.
        var result = Run(arguments, timeout + TimeSpan.FromSeconds(30), cancellationToken, redactArgument: credentials.Password);
        var (standardError, guestStatus) = TakeExitStatus(result.StandardError);

        // No status line means the command never finished: the guest killed it at the timeout
        // (VBoxManage then exits 20), or the host gave up waiting.
        var timedOut = guestStatus == null && (result.TimedOut || result.ExitCode == 20 || result.Elapsed >= timeout);
        if (guestStatus == null && !timedOut)
        {
            var detail = string.IsNullOrWhiteSpace(standardError) ? result.StandardOutput.Trim() : standardError.Trim();
            throw new InvalidOperationException($"Could not run the command in the VPS (VBoxManage exit {result.ExitCode}): {detail}{LoginHint(detail)}");
        }

        var commandResult = new VpsCommandResult(guestStatus ?? -1, result.StandardOutput, standardError, result.Elapsed, timedOut);

        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.RunCommand: Exit - exit code {commandResult.ExitCode}, {commandResult.StandardOutput.Length} chars out, {commandResult.StandardError.Length} chars err, {commandResult.Elapsed.TotalSeconds:0.0}s{(commandResult.TimedOut ? ", timed out" : string.Empty)}");
        return commandResult;
    }

    private const string ExitStatusMarker = "[automaton-exit-status:";

    /// <summary>VirtualBox's words for a refused guest login, turned into what to do about it.</summary>
    private static string LoginHint(string detail) =>
        detail.Contains("not able to logon", StringComparison.OrdinalIgnoreCase) || detail.Contains("authentication", StringComparison.OrdinalIgnoreCase)
            ? " - the VPS refused its guest login: check the user and password in Settings, VPS (or guest-credentials.txt when those are empty)."
            : string.Empty;

    /// <summary>Takes the status line the wrapper script wrote off the end of stderr.</summary>
    private static (string StandardError, int? Status) TakeExitStatus(string standardError)
    {
        var at = standardError.LastIndexOf(ExitStatusMarker, StringComparison.Ordinal);
        if (at < 0)
        {
            return (standardError, null);
        }

        var digits = new string(standardError[(at + ExitStatusMarker.Length)..].TakeWhile(char.IsDigit).ToArray());
        if (!int.TryParse(digits, out var status))
        {
            return (standardError, null);
        }

        // The wrapper writes a newline before the marker, in case the command's stderr did not end with one.
        var before = standardError[..at];
        if (before.EndsWith('\n'))
        {
            before = before[..^1];
        }

        return (before.TrimEnd('\r'), status);
    }

    /// <summary>Copies a host file or folder into the guest. Starts the VPS first if it is off.</summary>
    public void CopyToGuest(string hostPath, string guestPath, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.CopyToGuest: Entry - '{hostPath}' -> '{guestPath}'");
        if (string.IsNullOrWhiteSpace(hostPath) || !Path.IsPathFullyQualified(hostPath))
        {
            throw new ArgumentException("host_path must be a full Windows path, e.g. C:\\Users\\developer\\file.txt.", nameof(hostPath));
        }

        if (string.IsNullOrWhiteSpace(guestPath) || !guestPath.Trim().StartsWith('/'))
        {
            throw new ArgumentException("guest_path must be a full Linux path, e.g. /home/automaton/file.txt.", nameof(guestPath));
        }

        var isFolder = Directory.Exists(hostPath);
        if (!isFolder && !File.Exists(hostPath))
        {
            throw new FileNotFoundException($"There is no file or folder at {hostPath}.", hostPath);
        }

        EnsureRunning(cancellationToken);
        Copy("copyto", hostPath, guestPath.Trim(), isFolder, cancellationToken);
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.CopyToGuest: Exit - copied {(isFolder ? "folder" : "file")}");
    }

    /// <summary>Copies a guest file or folder out to the host. Starts the VPS first if it is off.</summary>
    public void CopyFromGuest(string guestPath, string hostPath, bool isFolder, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.CopyFromGuest: Entry - '{guestPath}' -> '{hostPath}', folder={isFolder}");
        if (string.IsNullOrWhiteSpace(guestPath) || !guestPath.Trim().StartsWith('/'))
        {
            throw new ArgumentException("guest_path must be a full Linux path, e.g. /home/automaton/file.txt.", nameof(guestPath));
        }

        if (string.IsNullOrWhiteSpace(hostPath) || !Path.IsPathFullyQualified(hostPath))
        {
            throw new ArgumentException("host_path must be a full Windows path, e.g. C:\\Users\\developer\\file.txt.", nameof(hostPath));
        }

        var parent = Path.GetDirectoryName(Path.GetFullPath(hostPath));
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        EnsureRunning(cancellationToken);
        Copy("copyfrom", guestPath.Trim(), hostPath, isFolder, cancellationToken);
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.CopyFromGuest: Exit - copied {(isFolder ? "folder" : "file")}");
    }

    private void Copy(string verb, string source, string destination, bool recursive, CancellationToken cancellationToken)
    {
        var credentials = ReadCredentials();
        using var passwordFile = new PasswordFile(credentials.Password);
        var arguments = new List<string>
        {
            "guestcontrol", Name, verb,
            $"--username={credentials.User}",
            $"--passwordfile={passwordFile.Path}"
        };

        if (recursive)
        {
            arguments.Add("--recursive");
        }

        // Full destination paths, not --target-directory, which VBoxManage 7.2 rejected (XVPS.md §0).
        arguments.Add(source);
        arguments.Add(destination);
        var result = Run(arguments, TimeSpan.FromMinutes(30), cancellationToken);
        var detail = result.StandardError.Trim();
        var hint = LoginHint(detail);
        if (hint.Length > 0)
        {
            throw new InvalidOperationException($"Could not {(verb == "copyto" ? "copy into" : "copy out of")} the VPS: {detail}{hint}");
        }

        result.ThrowIfFailed(verb == "copyto" ? "copy into the VPS" : "copy out of the VPS");
    }

    /// <summary>Starts the machine if it is not running and waits for its desktop. Call holding <see cref="_lifecycle"/>.</summary>
    private bool StartIfStopped(CancellationToken cancellationToken)
    {
        var state = ReadMachineInfo().GetValueOrDefault("VMState");
        var started = false;
        if (!string.Equals(state, "running", StringComparison.OrdinalIgnoreCase))
        {
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.StartIfStopped: '{Name}' is {state}; starting it");
            if (string.Equals(state, "paused", StringComparison.OrdinalIgnoreCase))
            {
                Run(new[] { "controlvm", Name, "resume" }, TimeSpan.FromMinutes(1), cancellationToken).ThrowIfFailed("resume the VPS");
            }
            else
            {
                // Headless: no window on Operator's desktop. ("separate" opened one every time.) Take
                // control attaches a window to the running machine and closing it leaves it running.
                Run(new[] { "startvm", Name, "--type", "headless" }, TimeSpan.FromMinutes(2), cancellationToken).ThrowIfFailed("start the VPS");
                started = true;
            }
        }

        WaitForDesktop(started, cancellationToken);
        return started;
    }

    /// <summary>Turns the machine off. Call holding <see cref="_lifecycle"/>.</summary>
    private void StopLocked(bool force, CancellationToken cancellationToken)
    {
        var state = ReadMachineInfo().GetValueOrDefault("VMState");
        if (IsOff(state))
        {
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.StopLocked: '{Name}' is already {state}");
            return;
        }

        if (!force)
        {
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.StopLocked: pressing '{Name}''s power button");
            Run(new[] { "controlvm", Name, "acpipowerbutton" }, TimeSpan.FromMinutes(1), cancellationToken);
            var deadline = DateTime.UtcNow + CleanShutdownTimeout;
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Thread.Sleep(2000);
                state = ReadMachineInfo().GetValueOrDefault("VMState");
                if (IsOff(state))
                {
                    AutomatonDebug.Log($"[VBOX] VirtualBoxVps.StopLocked: '{Name}' shut down cleanly ({state})");
                    return;
                }
            }

            AutomatonDebug.LogWarning($"[VBOX] VirtualBoxVps.StopLocked: '{Name}' still {state} {CleanShutdownTimeout.TotalSeconds:0}s after the power button; powering it off");
        }

        Run(new[] { "controlvm", Name, "poweroff" }, TimeSpan.FromMinutes(1), cancellationToken).ThrowIfFailed("power off the VPS");

        var off = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < off && !IsOff(ReadMachineInfo().GetValueOrDefault("VMState")))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Thread.Sleep(500);
        }

        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.StopLocked: '{Name}' powered off");
    }

    private static bool IsOff(string? state) =>
        state is not null && (state.Equals("poweroff", StringComparison.OrdinalIgnoreCase)
                              || state.Equals("aborted", StringComparison.OrdinalIgnoreCase)
                              || state.Equals("saved", StringComparison.OrdinalIgnoreCase));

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
            int.TryParse(ReadMachineInfo().GetValueOrDefault("GuestAdditionsRunLevel"), out var level);
            if (level >= 2)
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
        Run(new[] { "controlvm", Name, "setvideomodehint", ScreenWidth.ToString(), ScreenHeight.ToString(), "32" }, TimeSpan.FromMinutes(1), cancellationToken);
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

    /// <summary>
    /// What to do about a missing VPS. Building one takes 30-60 minutes and a 6.5 GB download, so
    /// the model is told to ask Operator first, and where the steps are.
    /// </summary>
    private const string BuildHint =
        "It can be built: ask Operator first (30-60 minutes, a 6.5 GB download, about 25 GB of disk), then follow " +
        "tools/vps/README.md in the Automaton repository - one script, tools/vps/New-AutomatonVps.ps1, does it all.";

    /// <summary>Throws plainly when there is no VirtualBox or no machine of this name.</summary>
    private void RequireMachine()
    {
        if (!File.Exists(VirtualBoxMachine.VBoxManagePath))
        {
            throw new InvalidOperationException($"VirtualBox is not installed (no {VirtualBoxMachine.VBoxManagePath}), so there is no VPS. Use the desktop instead. {BuildHint}");
        }

        if (ReadMachineInfo().GetValueOrDefault("VMState") == null)
        {
            throw new InvalidOperationException($"VirtualBox has no machine called '{Name}': the VPS has not been set up on this computer. {BuildHint}");
        }
    }

    private Dictionary<string, string> ReadMachineInfo()
    {
        var result = Run(new[] { "showvminfo", Name, "--machinereadable" }, TimeSpan.FromMinutes(1), CancellationToken.None);
        return ParseMachineReadable(result.StandardOutput);
    }

    private IReadOnlyList<VpsSnapshot> ListSnapshots()
    {
        var result = Run(new[] { "snapshot", Name, "list", "--machinereadable" }, TimeSpan.FromMinutes(1), CancellationToken.None);
        if (result.ExitCode != 0)
        {
            // "This machine does not have any snapshots" is an error exit, not an empty list.
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.ListSnapshots: none ({result.StandardError.Trim()})");
            return Array.Empty<VpsSnapshot>();
        }

        var values = ParseMachineReadable(result.StandardOutput);
        var currentUuid = values.GetValueOrDefault("CurrentSnapshotUUID");
        var snapshots = new List<VpsSnapshot>();

        // Keys are SnapshotName, SnapshotName-1, SnapshotName-1-1 ... one per node of the tree.
        foreach (var (key, name) in values.Where(kv => kv.Key.StartsWith("SnapshotName", StringComparison.Ordinal)))
        {
            var suffix = key["SnapshotName".Length..];
            var description = values.GetValueOrDefault("SnapshotDescription" + suffix) ?? string.Empty;
            var uuid = values.GetValueOrDefault("SnapshotUUID" + suffix);
            snapshots.Add(new VpsSnapshot(name, description, uuid != null && uuid == currentUuid));
        }

        return snapshots;
    }

    private string DescribeSnapshotNames()
    {
        var names = ListSnapshots().Select(s => s.Name).ToList();
        return names.Count == 0 ? "none" : string.Join(", ", names);
    }

    private static Dictionary<string, string> ParseMachineReadable(string output)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            var equals = trimmed.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            var key = trimmed[..equals].Trim('"');
            var value = trimmed[(equals + 1)..];
            if (value.Length >= 2 && value.StartsWith('"') && value.EndsWith('"'))
            {
                value = value[1..^1].Replace("\\\\", "\\").Replace("\\n", "\n");
            }

            values.TryAdd(key, value);
        }

        return values;
    }

    private string CredentialsPath(IReadOnlyDictionary<string, string> info)
    {
        // CfgFile is ...\VPS\automaton-vps\automaton-vps.vbox; the credentials sit in ...\VPS.
        var config = info.GetValueOrDefault("CfgFile");
        var machineFolder = string.IsNullOrEmpty(config) ? null : Path.GetDirectoryName(config);
        var vpsFolder = machineFolder == null ? null : Path.GetDirectoryName(machineFolder);
        return vpsFolder == null ? CredentialsFileName : Path.Combine(vpsFolder, CredentialsFileName);
    }

    /// <summary>The guest login set in Settings, when both halves are; null to fall back to the file.</summary>
    private (string User, string Password)? ConfiguredCredentials()
    {
        try
        {
            var config = _config?.Invoke();
            if (config != null && !string.IsNullOrWhiteSpace(config.GuestUser) && !string.IsNullOrEmpty(config.GuestPassword))
            {
                return (config.GuestUser.Trim(), config.GuestPassword);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[VBOX] VirtualBoxVps.ConfiguredCredentials: could not read the settings ({ex.Message}); using the file");
        }

        return null;
    }

    private (string User, string Password) ReadCredentials()
    {
        if (ConfiguredCredentials() is { } configured)
        {
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.ReadCredentials: using the login from Settings (user '{configured.User}')");
            return configured;
        }

        var path = CredentialsPath(ReadMachineInfo());
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"The VPS's guest login is not on this computer (not in Settings, and no {path}), so commands and copies cannot run in it. Computer use still works.");
        }

        string? user = null;
        string? password = null;
        foreach (var line in File.ReadAllLines(path))
        {
            var equals = line.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            var key = line[..equals].Trim();
            var value = line[(equals + 1)..].Trim();
            if (key.Equals("user", StringComparison.OrdinalIgnoreCase))
            {
                user = value;
            }
            else if (key.Equals("password", StringComparison.OrdinalIgnoreCase))
            {
                password = value;
            }
        }

        if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException($"{path} needs a user= line and a password= line.");
        }

        return (user, password);
    }

    private sealed record ProcessResult(string Arguments, int ExitCode, string StandardOutput, string StandardError, TimeSpan Elapsed, bool TimedOut)
    {
        public void ThrowIfFailed(string what)
        {
            if (TimedOut)
            {
                throw new TimeoutException($"Could not {what}: VBoxManage did not finish within {Elapsed.TotalSeconds:0}s.");
            }

            if (ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(StandardError) ? StandardOutput.Trim() : StandardError.Trim();
                throw new InvalidOperationException($"Could not {what}: {detail}");
            }
        }
    }

    /// <summary>
    /// Runs VBoxManage with each argument passed as-is (no shell, no quoting to get wrong), killing
    /// it on timeout or cancellation. <paramref name="redactArgument"/> is kept out of the log.
    /// </summary>
    private static ProcessResult Run(IEnumerable<string> arguments, TimeSpan timeout, CancellationToken cancellationToken, string? redactArgument = null)
    {
        var info = new ProcessStartInfo(VirtualBoxMachine.VBoxManagePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        var shown = string.Join(' ', info.ArgumentList);
        if (!string.IsNullOrEmpty(redactArgument))
        {
            shown = shown.Replace(redactArgument, "***");
        }

        var clock = Stopwatch.StartNew();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not run VBoxManage.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();

        var timedOut = false;
        try
        {
            if (!process.WaitForExitAsync(cancellationToken).Wait(timeout))
            {
                timedOut = true;
            }
        }
        catch (AggregateException ex) when (ex.InnerException is OperationCanceledException)
        {
            KillQuietly(process);
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.Run: cancelled after {clock.Elapsed.TotalSeconds:0.0}s - {shown}");
            throw new OperationCanceledException(cancellationToken);
        }

        if (timedOut)
        {
            KillQuietly(process);
            process.WaitForExit(5000);
        }

        var result = new ProcessResult(shown, timedOut ? -1 : process.ExitCode, output.Result, error.Result, clock.Elapsed, timedOut);
        AutomatonDebug.Log($"[VBOX] VirtualBoxVps.Run: exit {result.ExitCode} in {result.Elapsed.TotalSeconds:0.0}s{(timedOut ? " (timed out)" : string.Empty)} - {shown}");
        return result;
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"[VBOX] VirtualBoxVps.KillQuietly: {ex.Message}");
        }
    }

    /// <summary>The guest password in a temporary file for --passwordfile, deleted when disposed.</summary>
    private sealed class PasswordFile : IDisposable
    {
        public PasswordFile(string password)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"automaton-vps-{Guid.NewGuid():N}.txt");
            File.WriteAllText(Path, password);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                File.Delete(Path);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"[VBOX] VirtualBoxVps.PasswordFile: could not delete {Path}: {ex.Message}");
            }
        }
    }
}
