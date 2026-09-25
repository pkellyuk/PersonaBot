using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Automaton.Core.ModelStudio;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Music;

public enum MusicServerStartOutcome
{
    Started,

    /// <summary>Something already listens on the port - a server Automaton started, or one started by hand.</summary>
    AlreadyRunning,

    /// <summary>The settings or the ACE-Step checkout are not usable; see the message.</summary>
    NotConfigured
}

public sealed class MusicServerStartResult
{
    public MusicServerStartOutcome Outcome { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>What a start would run, worked out from the settings (so it can be checked and tested).</summary>
public sealed class MusicServerLaunchPlan
{
    public string PythonPath { get; init; } = string.Empty;
    public string WorkingDirectory { get; init; } = string.Empty;
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; }
}

/// <summary>The server Automaton started, recorded so any of its processes can find and stop it.</summary>
public sealed class MusicServerState
{
    public int ProcessId { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public int Port { get; set; }

    /// <summary>"desktop" or "chat" - which part of Automaton asked for it.</summary>
    public string StartedBy { get; set; } = string.Empty;
}

/// <summary>
/// Starts and stops the local ACE-Step API server (MUSIC.md §6) from any Automaton process - the
/// Music page in the desktop, or a chat's music_control tool in a headless host.
///
/// The server is its own process, not a child whose pipes the starter reads: a chat host is killed
/// outright when its chat is stopped, and a server writing to the pipes of a dead parent would die
/// on its next log line. So it runs under <c>cmd /c ... &gt; server.log 2&gt;&amp;1</c>, the log file is
/// what the Music page shows, and <c>server.json</c> records which process to stop. Lifetime:
/// - started by the desktop, it is put in the desktop's kill-on-close job;
/// - started by a chat host, it inherits the job the host itself is in - the desktop's - so it
///   outlives the chat but still goes when Automaton does.
/// </summary>
public sealed class MusicServerLauncher
{
    private static readonly JsonSerializerOptions StateJson = new() { WriteIndented = true };
    private static readonly object StateGate = new();

    public MusicServerLauncher(string? stateFolder = null)
    {
        StateFolder = string.IsNullOrWhiteSpace(stateFolder)
            ? Path.Combine(AutomatonPaths.HomeDirectory, "music-server")
            : stateFolder;
    }

    public string StateFolder { get; }
    public string StateFile => Path.Combine(StateFolder, "server.json");
    public string LogFile => Path.Combine(StateFolder, "server.log");
    public string PreviousLogFile => Path.Combine(StateFolder, "server.previous.log");

    /// <summary>
    /// Works out the command line for <paramref name="config"/>, or explains in
    /// <paramref name="problem"/> why it cannot be started from here.
    /// </summary>
    public static MusicServerLaunchPlan? Plan(MusicConfig config, out string problem)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var uri = config.ResolveServerUri();
        if (!IsLocalHost(uri.Host))
        {
            problem = $"The music server address ({uri}) is on another machine; start ACE-Step there. Automaton only starts a server on this PC.";
            return null;
        }

        var repo = config.ResolveRepoFolder();
        if (string.IsNullOrWhiteSpace(repo))
        {
            problem = "Set the ACE-Step folder (the checkout of ace-step/ACE-Step-1.5) on the Music page.";
            return null;
        }

        if (!Directory.Exists(repo))
        {
            problem = $"The ACE-Step folder does not exist: {repo}";
            return null;
        }

        var python = Path.Combine(repo, ".venv", "Scripts", "python.exe");
        if (!File.Exists(python))
        {
            problem = $"No Python environment in {repo}: .venv\\Scripts\\python.exe is missing. Run \"uv sync\" in that folder first.";
            return null;
        }

        var script = Path.Combine(repo, "acestep", "api_server.py");
        if (!File.Exists(script))
        {
            problem = $"{repo} does not look like ACE-Step 1.5: acestep\\api_server.py is missing.";
            return null;
        }

        var host = uri.Host is "localhost" or "[::1]" or "::1" ? "127.0.0.1" : uri.Host;
        var arguments = new List<string>
        {
            "-u",
            script,
            "--host",
            host,
            "--port",
            uri.Port.ToString(CultureInfo.InvariantCulture)
        };

        if (!string.IsNullOrWhiteSpace(config.ApiKey))
        {
            arguments.Add("--api-key");
            arguments.Add(config.ApiKey.Trim());
        }

        var environment = new Dictionary<string, string>
        {
            // Lazy loading keeps the cards free until a song is wanted (MUSIC.md §1).
            ["ACESTEP_NO_INIT"] = config.LoadModelsAtStart ? "false" : "true",
            ["PYTHONUNBUFFERED"] = "1",

            // The server prints non-ASCII; without these, output to a file gets the ANSI code
            // page and the first such line kills it with UnicodeEncodeError.
            ["PYTHONIOENCODING"] = "utf-8",
            ["PYTHONUTF8"] = "1"
        };

        if (!string.IsNullOrWhiteSpace(config.Gpu))
        {
            environment["CUDA_VISIBLE_DEVICES"] = config.Gpu.Trim();
        }

        problem = string.Empty;
        return new MusicServerLaunchPlan
        {
            PythonPath = python,
            WorkingDirectory = repo,
            Arguments = arguments,
            Environment = environment,
            Host = host,
            Port = uri.Port
        };
    }

    /// <summary>
    /// The <c>cmd.exe</c> argument string that sets <paramref name="plan"/>'s environment and runs
    /// it with its output in <paramref name="logFile"/>. With <c>/s</c>, cmd strips only the outermost
    /// pair of quotes, so every path inside keeps its own. The environment is set here rather than
    /// on the process because the server is started through ShellExecute (see <see cref="Start"/>),
    /// which takes no environment block.
    /// </summary>
    public static string BuildCommandLine(MusicServerLaunchPlan plan, string logFile)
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

        inner.Append(Quote(plan.PythonPath));
        foreach (var argument in plan.Arguments)
        {
            inner.Append(' ').Append(Quote(argument));
        }

        inner.Append(" > ").Append(Quote(logFile)).Append(" 2>&1");
        return $"/d /s /c \"{inner}\"";
    }

    /// <summary>
    /// Starts the server unless something already answers on its port. <paramref name="tieToThisProcess"/>
    /// puts it in this process's kill-on-close job - right for the desktop, wrong for a chat host,
    /// whose own death must not take the server with it.
    /// </summary>
    public MusicServerStartResult Start(MusicConfig config, string startedBy, bool tieToThisProcess)
    {
        AutomatonDebug.Log($"MusicServerLauncher.Start: Entry - startedBy={startedBy}, tie={tieToThisProcess}");
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var plan = Plan(config, out var problem);
        if (plan == null)
        {
            AutomatonDebug.LogWarning($"MusicServerLauncher.Start: Exit - not configured: {problem}");
            return new MusicServerStartResult { Outcome = MusicServerStartOutcome.NotConfigured, Message = problem };
        }

        lock (StateGate)
        {
            if (LlamaServerLauncher.IsPortInUse(plan.Port))
            {
                var ours = ReadLiveState();
                AutomatonDebug.Log($"MusicServerLauncher.Start: Exit - port {plan.Port} already listening (ours={ours != null})");
                return new MusicServerStartResult
                {
                    Outcome = MusicServerStartOutcome.AlreadyRunning,
                    Message = ours != null
                        ? $"The music server is already running (started by the {ours.StartedBy} at {ours.StartedAtUtc.ToLocalTime():HH:mm})."
                        : $"Something is already listening on port {plan.Port} (a music server started outside Automaton?); using it."
                };
            }

            Directory.CreateDirectory(StateFolder);
            RotateLog();

            // ShellExecute, not CreateProcess with inherited handles: a child started the usual way
            // inherits the starter's stdout, and a chat host's stdout is a pipe the desktop reads -
            // a server holding it would keep that pipe open long after the host was killed (seen in
            // testing: the reader waited for EOF that never came). A hidden window keeps it quiet.
            var startInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = BuildCommandLine(plan, LogFile),
                WorkingDirectory = plan.WorkingDirectory,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            AutomatonDebug.Log($"MusicServerLauncher.Start: {plan.PythonPath} on {plan.Host}:{plan.Port}, gpu='{config.Gpu}', lazy={!config.LoadModelsAtStart}, log={LogFile}");
            var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("cmd.exe did not start.");

            if (tieToThisProcess)
            {
                ChildProcessJob.Shared.TryAssign(process);
            }

            WriteState(new MusicServerState
            {
                ProcessId = process.Id,
                StartedAtUtc = process.StartTime.ToUniversalTime(),
                Port = plan.Port,
                StartedBy = startedBy
            });

            AutomatonDebug.Log($"MusicServerLauncher.Start: Exit - started pid {process.Id}");
            return new MusicServerStartResult { Outcome = MusicServerStartOutcome.Started, Message = "Starting the music server…" };
        }
    }

    /// <summary>Stops the server Automaton started. False when there is none (or it was started by hand).</summary>
    public bool Stop()
    {
        AutomatonDebug.Log("MusicServerLauncher.Stop: Entry");
        lock (StateGate)
        {
            var state = ReadLiveState(out var process);
            if (state == null || process == null)
            {
                DeleteState();
                AutomatonDebug.Log("MusicServerLauncher.Stop: Exit - no server started by Automaton is running");
                return false;
            }

            using (process)
            {
                try
                {
                    // The tree: cmd, uv's python trampoline, and the real interpreter under it.
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    AutomatonDebug.LogWarning($"MusicServerLauncher.Stop: kill of pid {state.ProcessId} failed - {ex.Message}");
                }
            }

            DeleteState();
            AutomatonDebug.Log($"MusicServerLauncher.Stop: Exit - stopped pid {state.ProcessId} (started by the {state.StartedBy})");
            return true;
        }
    }

    /// <summary>The server Automaton started, if its process is still the one recorded.</summary>
    public MusicServerState? ReadLiveState()
    {
        var state = ReadLiveState(out var process);
        process?.Dispose();
        return state;
    }

    private MusicServerState? ReadLiveState(out Process? process)
    {
        process = null;
        MusicServerState? state;
        try
        {
            if (!File.Exists(StateFile))
            {
                return null;
            }

            state = JsonSerializer.Deserialize<MusicServerState>(File.ReadAllText(StateFile));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AutomatonDebug.LogWarning($"MusicServerLauncher.ReadLiveState: {StateFile} unreadable - {ex.Message}");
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
    /// Polls /health every second until the server answers, the process Automaton started ends,
    /// or <paramref name="cancellationToken"/> fires. Null when it never came up.
    /// </summary>
    public async Task<MusicServerHealth?> WaitUntilReadyAsync(MusicConfig config, CancellationToken cancellationToken)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        AutomatonDebug.Log("MusicServerLauncher.WaitUntilReadyAsync: Entry");
        var waited = Stopwatch.StartNew();
        using var client = new AceStepClient(config.ResolveServerUri(), config.ApiKey);
        var startedByUs = ReadLiveState() != null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var health = await client.GetHealthAsync(cancellationToken).ConfigureAwait(false);
            if (health != null)
            {
                AutomatonDebug.Log($"MusicServerLauncher.WaitUntilReadyAsync: Exit - ready after {waited.Elapsed.TotalSeconds:0.0}s, models={health.ModelsInitialized}, model={health.LoadedModel}");
                return health;
            }

            if (startedByUs && ReadLiveState() == null)
            {
                AutomatonDebug.LogWarning($"MusicServerLauncher.WaitUntilReadyAsync: Exit - the server exited after {waited.Elapsed.TotalSeconds:0.0}s without answering; see {LogFile}");
                return null;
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
            AutomatonDebug.LogWarning($"MusicServerLauncher.RotateLog: could not keep the previous log - {ex.Message}");
        }
    }

    private void WriteState(MusicServerState state)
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
            AutomatonDebug.LogWarning($"MusicServerLauncher.DeleteState: {ex.Message}");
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
            AutomatonDebug.Log($"MusicServerLauncher.ShouldTieToThisProcess: {self.ProcessName} in a job={inJob}");
            return !inJob;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"MusicServerLauncher.ShouldTieToThisProcess: {ex.GetType().Name}: {ex.Message}; not tying");
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] out bool result);

    private static string Quote(string value)
    {
        if (value.Length > 0 && value.IndexOfAny([' ', '\t', '&', '(', ')', '^', '|', '<', '>', '"']) < 0)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static bool IsLocalHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
    }
}
