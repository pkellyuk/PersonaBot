using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Automaton.Core.ModelStudio;

namespace Automaton.Core.Services;

/// <summary>A local server to run: what, where, and on which port.</summary>
public sealed class DetachedServerPlan
{
    /// <summary>A short name for logs and messages ("music server", "speech-to-text server").</summary>
    public string Name { get; init; } = "server";

    public string Executable { get; init; } = string.Empty;
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    public string WorkingDirectory { get; init; } = string.Empty;
    public int Port { get; init; }
}

/// <summary>The server Automaton started, recorded so any of its processes can find and stop it.</summary>
public sealed class DetachedServerState
{
    public int ProcessId { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public int Port { get; set; }

    /// <summary>"desktop" or "chat" - which part of Automaton asked for it.</summary>
    public string StartedBy { get; set; } = string.Empty;
}

public enum DetachedServerStartOutcome
{
    Started,

    /// <summary>Something already listens on the port - a server Automaton started, or one started by hand.</summary>
    AlreadyRunning
}

/// <summary>
/// Runs a local server as its own process, findable and stoppable from any Automaton process (first
/// built for Music, MUSIC.md §6; now shared with live voice's speech servers, LIVEVOICE.md §5).
///
/// The server is not a child whose pipes the starter reads: a chat host is killed outright when its
/// chat is stopped, and a server writing to a dead parent's pipes would die on its next log line.
/// So it runs under <c>cmd /c ... &gt; server.log 2&gt;&amp;1</c> through ShellExecute (which passes no
/// handles - a normal child held a chat host's stdout pipe open after the host was gone), and
/// <c>server.json</c> records which process to stop. Started by the desktop it is put in the
/// desktop's kill-on-close job; started by a chat host it inherits the job the host is in.
/// </summary>
public sealed class DetachedServer
{
    private static readonly JsonSerializerOptions StateJson = new() { WriteIndented = true };
    private static readonly object StateGate = new();

    public DetachedServer(string stateFolder)
    {
        if (string.IsNullOrWhiteSpace(stateFolder))
        {
            throw new ArgumentException("A state folder is required.", nameof(stateFolder));
        }

        StateFolder = stateFolder;
    }

    public string StateFolder { get; }
    public string StateFile => Path.Combine(StateFolder, "server.json");
    public string LogFile => Path.Combine(StateFolder, "server.log");
    public string PreviousLogFile => Path.Combine(StateFolder, "server.previous.log");

    /// <summary>
    /// The <c>cmd.exe</c> argument string that sets <paramref name="plan"/>'s environment and runs
    /// it with its output in <paramref name="logFile"/>. With <c>/s</c>, cmd strips only the outermost
    /// pair of quotes, so every path inside keeps its own. The environment is set here rather than
    /// on the process because ShellExecute takes no environment block.
    /// </summary>
    public static string BuildCommandLine(DetachedServerPlan plan, string logFile)
    {
        if (plan == null)
        {
            throw new ArgumentNullException(nameof(plan));
        }

        if (string.IsNullOrWhiteSpace(logFile))
        {
            throw new ArgumentException("A log file is required.", nameof(logFile));
        }

        var inner = new StringBuilder();
        foreach (var (name, value) in plan.Environment.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            // set "NAME=value" keeps &, | and spaces in the value literal; a quote cannot be kept,
            // so it is dropped (none of the values Automaton sets has one).
            inner.Append("set \"").Append(name).Append('=').Append(value.Replace("\"", string.Empty)).Append("\"&& ");
        }

        inner.Append(Quote(plan.Executable));
        foreach (var argument in plan.Arguments)
        {
            inner.Append(' ').Append(Quote(argument));
        }

        inner.Append(" > ").Append(Quote(logFile)).Append(" 2>&1");
        return $"/d /s /c \"{inner}\"";
    }

    /// <summary>
    /// Starts the server unless something already answers on its port. <paramref name="tieToThisProcess"/>
    /// puts it in this process's kill-on-close job - right for the desktop, wrong for a chat host.
    /// Returns the outcome and a message for the user.
    /// </summary>
    public (DetachedServerStartOutcome Outcome, string Message) Start(DetachedServerPlan plan, string startedBy, bool tieToThisProcess)
    {
        if (plan == null)
        {
            throw new ArgumentNullException(nameof(plan));
        }

        AutomatonDebug.Log($"DetachedServer.Start: Entry - {plan.Name}, {plan.Executable} on port {plan.Port}, startedBy={startedBy}, tie={tieToThisProcess}");
        lock (StateGate)
        {
            if (LlamaServerLauncher.IsPortInUse(plan.Port))
            {
                var ours = ReadLiveState();
                AutomatonDebug.Log($"DetachedServer.Start: Exit - port {plan.Port} already listening (ours={ours != null})");
                return (DetachedServerStartOutcome.AlreadyRunning, ours != null
                    ? $"The {plan.Name} is already running (started by the {ours.StartedBy} at {ours.StartedAtUtc.ToLocalTime():HH:mm})."
                    : $"Something is already listening on port {plan.Port} (a {plan.Name} started outside Automaton?); using it.");
            }

            Directory.CreateDirectory(StateFolder);
            RotateLog();

            var startInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(System.Environment.SystemDirectory, "cmd.exe"),
                Arguments = BuildCommandLine(plan, LogFile),
                WorkingDirectory = plan.WorkingDirectory,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("cmd.exe did not start.");

            if (tieToThisProcess)
            {
                ChildProcessJob.Shared.TryAssign(process);
            }

            WriteState(new DetachedServerState
            {
                ProcessId = process.Id,
                StartedAtUtc = process.StartTime.ToUniversalTime(),
                Port = plan.Port,
                StartedBy = startedBy
            });

            AutomatonDebug.Log($"DetachedServer.Start: Exit - started pid {process.Id}, log {LogFile}");
            return (DetachedServerStartOutcome.Started, $"Starting the {plan.Name}…");
        }
    }

    /// <summary>Stops the server Automaton started. False when there is none (or it was started by hand).</summary>
    public bool Stop()
    {
        AutomatonDebug.Log($"DetachedServer.Stop: Entry - {StateFolder}");
        lock (StateGate)
        {
            var state = ReadLiveState(out var process);
            if (state == null || process == null)
            {
                DeleteState();
                AutomatonDebug.Log("DetachedServer.Stop: Exit - no server started by Automaton is running");
                return false;
            }

            using (process)
            {
                try
                {
                    // The tree: cmd, and everything under it (uv's python trampoline and the real
                    // interpreter, for example).
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    AutomatonDebug.LogWarning($"DetachedServer.Stop: kill of pid {state.ProcessId} failed - {ex.Message}");
                }
            }

            DeleteState();
            AutomatonDebug.Log($"DetachedServer.Stop: Exit - stopped pid {state.ProcessId} (started by the {state.StartedBy})");
            return true;
        }
    }

    /// <summary>The server Automaton started, if its process is still the one recorded.</summary>
    public DetachedServerState? ReadLiveState()
    {
        var state = ReadLiveState(out var process);
        process?.Dispose();
        return state;
    }

    private DetachedServerState? ReadLiveState(out Process? process)
    {
        process = null;
        DetachedServerState? state;
        try
        {
            if (!File.Exists(StateFile))
            {
                return null;
            }

            state = JsonSerializer.Deserialize<DetachedServerState>(File.ReadAllText(StateFile));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AutomatonDebug.LogWarning($"DetachedServer.ReadLiveState: {StateFile} unreadable - {ex.Message}");
            return null;
        }

        if (state == null || state.ProcessId <= 0)
        {
            return null;
        }

        try
        {
            var candidate = Process.GetProcessById(state.ProcessId);

            // A pid is reused once its process has gone; the start time tells ours from a stranger.
            if (Math.Abs((candidate.StartTime.ToUniversalTime() - state.StartedAtUtc).TotalSeconds) > 2 || candidate.HasExited)
            {
                candidate.Dispose();
                return null;
            }

            process = candidate;
            return state;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Waits until <paramref name="isReady"/> says so, the process Automaton started ends, or
    /// <paramref name="cancellationToken"/> fires. False when it never came up.
    /// </summary>
    public async Task<bool> WaitUntilReadyAsync(Func<CancellationToken, Task<bool>> isReady, CancellationToken cancellationToken)
    {
        if (isReady == null)
        {
            throw new ArgumentNullException(nameof(isReady));
        }

        var waited = Stopwatch.StartNew();
        var startedByUs = ReadLiveState() != null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await isReady(cancellationToken).ConfigureAwait(false))
            {
                AutomatonDebug.Log($"DetachedServer.WaitUntilReadyAsync: ready after {waited.Elapsed.TotalSeconds:0.0}s ({StateFolder})");
                return true;
            }

            if (startedByUs && ReadLiveState() == null)
            {
                AutomatonDebug.LogWarning($"DetachedServer.WaitUntilReadyAsync: the server exited after {waited.Elapsed.TotalSeconds:0.0}s without answering; see {LogFile}");
                return false;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The last <paramref name="maxChars"/> characters of the server's log, read while it is being
    /// written, ignoring anything before byte <paramref name="fromByte"/> (the point the user cleared it).
    /// </summary>
    public string ReadLogTail(int maxChars = 100_000, long fromByte = 0)
    {
        try
        {
            if (!File.Exists(LogFile))
            {
                return string.Empty;
            }

            using var stream = new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var start = Math.Max(Math.Clamp(fromByte, 0, length), length - (long)maxChars * 2);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd();
            return text.Length > maxChars ? text[^maxChars..] : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"(could not read {LogFile}: {ex.Message})";
        }
    }

    public long LogLength()
    {
        try
        {
            return File.Exists(LogFile) ? new FileInfo(LogFile).Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Whether a server started from this process should be put in its kill-on-close job. A chat
    /// host already runs inside the desktop's job, so a server it starts inherits that job and
    /// outlives the host; tying it to the host as well would kill it with the chat. A process in no
    /// job (the desktop) ties it, so a hard kill of Automaton still takes the server down.
    /// </summary>
    public static bool ShouldTieToThisProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var self = Process.GetCurrentProcess();
            var inJob = IsProcessInJob(self.Handle, IntPtr.Zero, out var result) && result;
            AutomatonDebug.Log($"DetachedServer.ShouldTieToThisProcess: {self.ProcessName} in a job={inJob}");
            return !inJob;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"DetachedServer.ShouldTieToThisProcess: {ex.GetType().Name}: {ex.Message}; not tying");
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] out bool result);

    private void RotateLog()
    {
        try
        {
            if (File.Exists(LogFile))
            {
                File.Move(LogFile, PreviousLogFile, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AutomatonDebug.LogWarning($"DetachedServer.RotateLog: could not keep the previous log - {ex.Message}");
        }
    }

    private void WriteState(DetachedServerState state)
    {
        var temp = StateFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, StateJson));
        File.Move(temp, StateFile, overwrite: true);
    }

    private void DeleteState()
    {
        try
        {
            if (File.Exists(StateFile))
            {
                File.Delete(StateFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AutomatonDebug.LogWarning($"DetachedServer.DeleteState: {ex.Message}");
        }
    }

    private static string Quote(string value)
    {
        if (value.Length > 0 && value.IndexOfAny([' ', '\t', '&', '(', ')', '^', '|', '<', '>', '"']) < 0)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
