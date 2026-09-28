using System.Globalization;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Faces;

public enum FaceServerStartOutcome
{
    Started,

    /// <summary>Something already listens on the port - a server Automaton started, or one started by hand.</summary>
    AlreadyRunning,

    /// <summary>The settings, the FaceDetect folder or Python are not usable; see the message.</summary>
    NotConfigured
}

public sealed record FaceServerStartResult(FaceServerStartOutcome Outcome, string Message);

/// <summary>
/// Starts and stops the local face server (face_server.py, beside Automaton's executable) from any
/// Automaton process - the Models page's Faces tab, or a chat's face_detect tool in a headless
/// host. Same lifetime rules as the music server: its own process under <c>cmd /c ... &gt; server.log</c>,
/// with <c>server.json</c> recording which process to stop (see <see cref="DetachedServer"/>).
/// </summary>
public sealed class FaceServerLauncher
{
    /// <summary>Where the server script is copied, relative to the executable.</summary>
    public const string ScriptRelativePath = "face-server\\face_server.py";

    private readonly DetachedServer _server;

    public FaceServerLauncher(string? stateFolder = null)
    {
        StateFolder = string.IsNullOrWhiteSpace(stateFolder)
            ? Path.Combine(AutomatonPaths.HomeDirectory, "face-server")
            : stateFolder;
        _server = new DetachedServer(StateFolder);
    }

    public string StateFolder { get; }

    public string LogFile => _server.LogFile;

    public static string ScriptPath => Path.Combine(AppContext.BaseDirectory, ScriptRelativePath);

    /// <summary>What a start would run, or null with the reason in <paramref name="problem"/>.</summary>
    public static DetachedServerPlan? Plan(FaceDetectConfig config, out string problem)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var uri = config.ResolveServerUri();
        if (!IsLocalHost(uri.Host))
        {
            problem = $"The face server address ({uri}) is on another machine; Automaton only starts a server on this PC.";
            return null;
        }

        var folder = config.ResolveFolder();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            problem = string.IsNullOrWhiteSpace(folder)
                ? "Set the FaceDetect folder (it holds yolo26s.pt) on the Models page, Faces tab."
                : $"The FaceDetect folder does not exist: {folder}";
            return null;
        }

        if (!File.Exists(Path.Combine(folder, "yolo26s.pt")))
        {
            problem = $"{folder} has no yolo26s.pt, the person detection model FaceDetect uses.";
            return null;
        }

        var python = config.ResolvePython();
        if (string.IsNullOrWhiteSpace(python) || !File.Exists(python))
        {
            problem = string.IsNullOrWhiteSpace(python)
                ? "No Python found. Set python.exe (the one with ultralytics and insightface) on the Faces tab."
                : $"Python is not at {python}.";
            return null;
        }

        var script = ScriptPath;
        if (!File.Exists(script))
        {
            problem = $"The face server script is missing: {script}. Rebuild Automaton.";
            return null;
        }

        var host = uri.Host is "localhost" or "[::1]" or "::1" ? "127.0.0.1" : uri.Host;
        var arguments = new List<string>
        {
            "-u",
            script,
            "--host", host,
            "--port", uri.Port.ToString(CultureInfo.InvariantCulture),
            "--folder", folder,
            "--camera", config.CameraIndex.ToString(CultureInfo.InvariantCulture),
            "--yolo-device", string.IsNullOrWhiteSpace(config.YoloDevice) ? "cuda:1" : config.YoloDevice.Trim(),
            "--face-ctx", config.FaceGpu.ToString(CultureInfo.InvariantCulture),
            "--threshold", config.MatchThreshold.ToString(CultureInfo.InvariantCulture)
        };

        var database = config.ResolveDatabasePath();
        if (!string.IsNullOrWhiteSpace(database))
        {
            arguments.Add("--db");
            arguments.Add(database);
        }

        problem = string.Empty;
        return new DetachedServerPlan
        {
            Name = "face server",
            Executable = python,
            Arguments = arguments,
            Environment = new Dictionary<string, string>
            {
                ["PYTHONUNBUFFERED"] = "1",
                ["PYTHONIOENCODING"] = "utf-8",
                ["PYTHONUTF8"] = "1"
            },
            WorkingDirectory = folder,
            Port = uri.Port
        };
    }

    /// <summary>
    /// Starts the server unless something already answers on its port. <paramref name="tieToThisProcess"/>
    /// puts it in this process's kill-on-close job - right for the desktop, wrong for a chat host.
    /// </summary>
    public FaceServerStartResult Start(FaceDetectConfig config, string startedBy, bool tieToThisProcess)
    {
        AutomatonDebug.Log($"FaceServerLauncher.Start: Entry - startedBy={startedBy}, tie={tieToThisProcess}");
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var plan = Plan(config, out var problem);
        if (plan == null)
        {
            AutomatonDebug.LogWarning($"FaceServerLauncher.Start: Exit - not configured: {problem}");
            return new FaceServerStartResult(FaceServerStartOutcome.NotConfigured, problem);
        }

        AutomatonDebug.Log($"FaceServerLauncher.Start: {plan.Executable} on port {plan.Port}, yolo={config.YoloDevice}, faceGpu={config.FaceGpu}, camera={config.CameraIndex}");
        var (outcome, message) = _server.Start(plan, startedBy, tieToThisProcess);
        AutomatonDebug.Log($"FaceServerLauncher.Start: Exit - {outcome}: {message}");
        return new FaceServerStartResult(
            outcome == DetachedServerStartOutcome.Started ? FaceServerStartOutcome.Started : FaceServerStartOutcome.AlreadyRunning,
            message);
    }

    /// <summary>Stops the server Automaton started. False when there is none (or it was started by hand).</summary>
    public bool Stop()
    {
        var stopped = _server.Stop();
        AutomatonDebug.Log($"FaceServerLauncher.Stop: {(stopped ? "stopped" : "nothing Automaton started was running")}");
        return stopped;
    }

    public DetachedServerState? ReadLiveState() => _server.ReadLiveState();

    /// <summary>
    /// Waits until the server answers and its models have loaded (about ten seconds), the process
    /// ends, or <paramref name="cancellationToken"/> fires. Null when it never became ready.
    /// </summary>
    public async Task<FaceServerHealth?> WaitUntilReadyAsync(FaceDetectConfig config, CancellationToken cancellationToken)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        using var client = new FaceDetectClient(config.ResolveServerUri());
        FaceServerHealth? health = null;
        var ready = await _server.WaitUntilReadyAsync(async token =>
        {
            health = await client.GetHealthAsync(token).ConfigureAwait(false);
            return health != null && (!health.Loading || !string.IsNullOrWhiteSpace(health.Error));
        }, cancellationToken).ConfigureAwait(false);
        AutomatonDebug.Log($"FaceServerLauncher.WaitUntilReadyAsync: answered={ready}, modelsReady={health?.Ready}, error='{health?.Error}'");
        return ready ? health : null;
    }

    public string ReadLogTail(int maxChars = 20_000) => _server.ReadLogTail(maxChars, 0);

    /// <inheritdoc cref="DetachedServer.ShouldTieToThisProcess"/>
    public static bool ShouldTieToThisProcess() => DetachedServer.ShouldTieToThisProcess();

    private static bool IsLocalHost(string host) =>
        host is "127.0.0.1" or "localhost" or "[::1]" or "::1" ||
        string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
}
