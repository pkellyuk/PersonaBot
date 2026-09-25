using System.Globalization;
using System.Net;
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
    private readonly DetachedServer _server;

    public MusicServerLauncher(string? stateFolder = null)
    {
        StateFolder = string.IsNullOrWhiteSpace(stateFolder)
            ? Path.Combine(AutomatonPaths.HomeDirectory, "music-server")
            : stateFolder;
        _server = new DetachedServer(StateFolder);
    }

    public string StateFolder { get; }
    public string StateFile => _server.StateFile;
    public string LogFile => _server.LogFile;
    public string PreviousLogFile => _server.PreviousLogFile;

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

    /// <summary>The <c>cmd.exe</c> arguments that run <paramref name="plan"/> (see <see cref="DetachedServer.BuildCommandLine"/>).</summary>
    public static string BuildCommandLine(MusicServerLaunchPlan plan, string logFile) =>
        DetachedServer.BuildCommandLine(ToDetachedPlan(plan ?? throw new ArgumentNullException(nameof(plan))), logFile);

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

        AutomatonDebug.Log($"MusicServerLauncher.Start: {plan.PythonPath} on {plan.Host}:{plan.Port}, gpu='{config.Gpu}', lazy={!config.LoadModelsAtStart}");
        var (outcome, message) = _server.Start(ToDetachedPlan(plan), startedBy, tieToThisProcess);
        AutomatonDebug.Log($"MusicServerLauncher.Start: Exit - {outcome}");
        return new MusicServerStartResult
        {
            Outcome = outcome == DetachedServerStartOutcome.Started ? MusicServerStartOutcome.Started : MusicServerStartOutcome.AlreadyRunning,
            Message = message
        };
    }

    /// <summary>Stops the server Automaton started. False when there is none (or it was started by hand).</summary>
    public bool Stop() => _server.Stop();

    /// <summary>The server Automaton started, if its process is still the one recorded.</summary>
    public DetachedServerState? ReadLiveState() => _server.ReadLiveState();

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

        using var client = new AceStepClient(config.ResolveServerUri(), config.ApiKey);
        MusicServerHealth? health = null;
        var ready = await _server.WaitUntilReadyAsync(async token =>
        {
            health = await client.GetHealthAsync(token).ConfigureAwait(false);
            return health != null;
        }, cancellationToken).ConfigureAwait(false);
        AutomatonDebug.Log($"MusicServerLauncher.WaitUntilReadyAsync: ready={ready}, models={health?.ModelsInitialized}, model={health?.LoadedModel}");
        return ready ? health : null;
    }

    public string ReadLogTail(int maxChars = 100_000, long fromByte = 0) => _server.ReadLogTail(maxChars, fromByte);

    public long LogLength() => _server.LogLength();

    /// <inheritdoc cref="DetachedServer.ShouldTieToThisProcess"/>
    public static bool ShouldTieToThisProcess() => DetachedServer.ShouldTieToThisProcess();

    private static DetachedServerPlan ToDetachedPlan(MusicServerLaunchPlan plan) => new()
    {
        Name = "music server",
        Executable = plan.PythonPath,
        Arguments = plan.Arguments,
        Environment = plan.Environment,
        WorkingDirectory = plan.WorkingDirectory,
        Port = plan.Port
    };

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
