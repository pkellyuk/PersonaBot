using System.Diagnostics;
using System.Globalization;
using System.Net;
using Automaton.Core.ModelStudio;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Music;

public enum MusicServerStartOutcome
{
    Started,

    /// <summary>Something already listens on the port, or another Automaton owns the server.</summary>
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
/// Starts and stops the local ACE-Step API server (MUSIC.md §6). A thin layer over
/// <see cref="LlamaServerLauncher"/>, which already gives the cross-process instance lock, the port
/// check, the job object that takes the server down with Automaton, and a tree kill on Stop. Owned by
/// the desktop, like whisper-server; the chat hosts only talk to the server over HTTP.
/// </summary>
public sealed class MusicServerLauncher : IDisposable
{
    public const string InstanceName = "automaton-music-acestep";

    private readonly LlamaServerLauncher _launcher = new(InstanceName);

    public MusicServerLauncher()
    {
        _launcher.OutputReceived += line => OutputReceived?.Invoke(line);
        _launcher.Exited += code => Exited?.Invoke(code);
    }

    /// <summary>A line of the server's output, off the UI thread.</summary>
    public event Action<string>? OutputReceived;

    /// <summary>The server process ended (exit code), off the UI thread.</summary>
    public event Action<int>? Exited;

    /// <summary>True while a server this launcher started is running.</summary>
    public bool IsRunning => _launcher.IsRunning;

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
            problem = "Set the ACE-Step folder (the checkout of ace-step/ACE-Step-1.5).";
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

            // The server prints non-ASCII; a GUI-launched child otherwise gets the ANSI code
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

    public MusicServerStartResult Start(MusicConfig config)
    {
        AutomatonDebug.Log("MusicServerLauncher.Start: Entry");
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

        AutomatonDebug.Log($"MusicServerLauncher.Start: {plan.PythonPath} in {plan.WorkingDirectory}, {plan.Host}:{plan.Port}, gpu='{config.Gpu}', lazy={!config.LoadModelsAtStart}");
        var started = _launcher.Start(
            plan.PythonPath,
            plan.Arguments,
            plan.WorkingDirectory,
            string.Empty,
            plan.Port,
            plan.Environment);

        if (!started)
        {
            AutomatonDebug.Log($"MusicServerLauncher.Start: Exit - port {plan.Port} already serving or another instance owns it");
            return new MusicServerStartResult
            {
                Outcome = MusicServerStartOutcome.AlreadyRunning,
                Message = $"Something is already listening on port {plan.Port} (a server started earlier, or by another Automaton); using it."
            };
        }

        AutomatonDebug.Log("MusicServerLauncher.Start: Exit - started");
        return new MusicServerStartResult { Outcome = MusicServerStartOutcome.Started, Message = "Starting the music server…" };
    }

    public void Stop()
    {
        AutomatonDebug.Log($"MusicServerLauncher.Stop: running={_launcher.IsRunning}");
        _launcher.Stop();
    }

    /// <summary>
    /// Polls /health every second until the server answers, the process this launcher started
    /// exits, or <paramref name="cancellationToken"/> fires. Null when it never came up.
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
        var startedHere = _launcher.IsRunning;
        while (!cancellationToken.IsCancellationRequested)
        {
            var health = await client.GetHealthAsync(cancellationToken).ConfigureAwait(false);
            if (health != null)
            {
                AutomatonDebug.Log($"MusicServerLauncher.WaitUntilReadyAsync: Exit - ready after {waited.Elapsed.TotalSeconds:0.0}s, models={health.ModelsInitialized}, model={health.LoadedModel}");
                return health;
            }

            if (startedHere && !_launcher.IsRunning)
            {
                AutomatonDebug.LogWarning($"MusicServerLauncher.WaitUntilReadyAsync: Exit - the server exited after {waited.Elapsed.TotalSeconds:0.0}s without answering");
                return null;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }

        AutomatonDebug.Log("MusicServerLauncher.WaitUntilReadyAsync: Exit - cancelled");
        return null;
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

    public void Dispose()
    {
        AutomatonDebug.Log("MusicServerLauncher.Dispose");
        _launcher.Dispose();
    }
}
