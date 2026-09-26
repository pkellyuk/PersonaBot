using System.Globalization;
using Automaton.Core.Services;

namespace Automaton.Core.Voice;

/// <summary>
/// Starts and stops NeMo-Speech.cpp serving Nemotron streaming ASR (LIVEVOICE.md §2.4, §5), on the
/// same detached-process pattern as the music server: own process, log file, state file, stoppable
/// from any Automaton process.
/// </summary>
public sealed class SpeechToTextServer
{
    /// <summary>What Nemotron needed on the 3060 in phase 0 (about 1.3 GB), with headroom.</summary>
    public const int NeededMb = 1800;

    private readonly DetachedServer _server;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };

    public SpeechToTextServer(string? stateFolder = null)
    {
        _server = new DetachedServer(string.IsNullOrWhiteSpace(stateFolder)
            ? Path.Combine(AutomatonPaths.HomeDirectory, "voice-servers", "stt")
            : stateFolder);
    }

    public DetachedServer Process => _server;

    public static string ExecutablePath(LiveVoiceConfig config) =>
        Path.Combine(config.ResolveSttFolder(), "bin", "nemo-speech.exe");

    /// <summary>
    /// The command for <paramref name="config"/> on <paramref name="device"/>, or null with the
    /// reason when it cannot be run from here.
    /// </summary>
    public static DetachedServerPlan? Plan(LiveVoiceConfig config, string device, out string problem)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var exe = ExecutablePath(config);
        if (!File.Exists(exe))
        {
            problem = $"NeMo-Speech.cpp is not at {exe}. Unpack the Windows CUDA release there (LIVEVOICE.md §10a).";
            return null;
        }

        problem = string.Empty;
        return new DetachedServerPlan
        {
            Name = "speech-to-text server",
            Executable = exe,
            Arguments =
            [
                "serve",
                "--asr-model", string.IsNullOrWhiteSpace(config.SttModel) ? "nemotron-en" : config.SttModel.Trim(),
                "--device", device,
                "--host", "127.0.0.1",
                "--port", config.SttPort.ToString(CultureInfo.InvariantCulture),
                "--no-ui"
            ],
            Environment = new Dictionary<string, string>
            {
                // So "cuda:1" means nvidia-smi's card 1, which is how the card was chosen.
                ["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID"
            },
            WorkingDirectory = config.ResolveSttFolder(),
            Port = config.SttPort
        };
    }

    /// <summary>Starts the server on a card with room (or the CPU) and waits until it is ready.</summary>
    // One start at a time in this process: the chat's Live button and the Director starting
    // together each launched a server on the same port, and the loser died "before it was ready".
    // The second caller now waits, then finds the first one's server already running.
    private static readonly SemaphoreSlim StartGate = new(1, 1);

    public async Task<(bool Ready, string Message)> StartAsync(LiveVoiceConfig config, string startedBy, bool tieToThisProcess, CancellationToken cancellationToken)
    {
        await StartGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await StartCoreAsync(config, startedBy, tieToThisProcess, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            StartGate.Release();
        }
    }

    private async Task<(bool Ready, string Message)> StartCoreAsync(LiveVoiceConfig config, string startedBy, bool tieToThisProcess, CancellationToken cancellationToken)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        AutomatonDebug.Log($"[LIVEVOICE] SpeechToTextServer.StartAsync: Entry - startedBy={startedBy}");
        if (await IsReadyAsync(config.SttPort, cancellationToken).ConfigureAwait(false))
        {
            return (true, "The speech-to-text server is already running.");
        }

        var device = GpuPlacement.Choose(config.SttDevice, NeededMb, GpuPlacement.Query());
        var plan = Plan(config, device, out var problem);
        if (plan == null)
        {
            AutomatonDebug.LogWarning($"[LIVEVOICE] SpeechToTextServer.StartAsync: Exit - {problem}");
            return (false, problem);
        }

        await EnsureModelAsync(plan.Executable, plan.Arguments[2], cancellationToken).ConfigureAwait(false);
        var (_, message) = _server.Start(plan, startedBy, tieToThisProcess);
        var ready = await _server.WaitUntilReadyAsync(token => IsReadyAsync(config.SttPort, token), cancellationToken).ConfigureAwait(false);
        AutomatonDebug.Log($"[LIVEVOICE] SpeechToTextServer.StartAsync: Exit - ready={ready} on {device}");
        return ready
            ? (true, $"Speech-to-text is running on {(device == "cpu" ? "the CPU" : device)}.")
            : (false, $"{message} It stopped before it was ready; see {_server.LogFile}.");
    }

    public bool Stop() => _server.Stop();

    /// <summary>GET /ready: <c>{"ready":true}</c> once the model is loaded.</summary>
    public async Task<bool> IsReadyAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync($"http://127.0.0.1:{port}/ready", cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode &&
                   (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Contains("\"ready\":true", StringComparison.Ordinal);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Downloads the model on first use (<c>nemo-speech pull</c>), so the first start does not look
    /// like a hang while serve fetches 670 MB behind a silent port.
    /// </summary>
    private static async Task EnsureModelAsync(string exe, string model, CancellationToken cancellationToken)
    {
        var start = new System.Diagnostics.ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("pull");
        start.ArgumentList.Add(model);
        AutomatonDebug.Log($"[LIVEVOICE] SpeechToTextServer.EnsureModelAsync: nemo-speech pull {model}");
        using var process = System.Diagnostics.Process.Start(start)
            ?? throw new InvalidOperationException("nemo-speech pull did not start.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        AutomatonDebug.Log($"[LIVEVOICE] SpeechToTextServer.EnsureModelAsync: exit {process.ExitCode}: {(await errors.ConfigureAwait(false)).Trim().Split('\n').LastOrDefault()}");
        _ = await output.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"nemo-speech pull {model} failed (exit {process.ExitCode}).");
        }
    }
}
