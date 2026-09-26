using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Services;

namespace Automaton.Core.Voice;

/// <summary>One piece of speech: mono samples, their rate, and when each word is spoken.</summary>
public sealed class SpokenAudio
{
    public float[] Samples { get; init; } = [];
    public int SampleRate { get; init; }
    public IReadOnlyList<WordTiming> Words { get; init; } = [];
}

/// <summary>Speech for live voice (LIVEVOICE.md §2.5), a piece at a time.</summary>
public interface ITextToSpeech : IDisposable
{
    string Name { get; }

    Task<SpokenAudio> SynthesizeAsync(string text, CancellationToken cancellationToken);
}

/// <summary>
/// Kokoro-82M through Kokoro-FastAPI's <c>/dev/captioned_speech</c>, non-streaming: JSON with the
/// audio as base64 16-bit PCM at 24 kHz and word timestamps (api/src/routers/development.py,
/// CaptionedSpeechResponse). Streaming within a piece is not needed: the chunker already hands it
/// a sentence at a time, and a sentence took ~100 ms on a GPU in phase 0.
/// </summary>
public sealed class KokoroTextToSpeech : ITextToSpeech
{
    public const int SampleRate = 24000;

    private readonly HttpClient _http;
    private readonly Uri _server;
    private readonly string _voice;
    private readonly double _speed;

    public KokoroTextToSpeech(Uri server, string voice = "af_heart", double speed = 1.0, HttpMessageHandler? handler = null)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _voice = string.IsNullOrWhiteSpace(voice) ? "af_heart" : voice.Trim();
        _speed = Math.Clamp(speed, 0.5, 2.0);
        _http = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public static Uri ServerFor(int port) => new($"http://127.0.0.1:{port}/");

    public string Name => $"Kokoro ({_voice})";

    public async Task<SpokenAudio> SynthesizeAsync(string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new SpokenAudio { SampleRate = SampleRate };
        }

        var started = DateTime.UtcNow;
        var request = new JsonObject
        {
            ["model"] = "kokoro",
            ["input"] = text,
            ["voice"] = _voice,
            ["speed"] = _speed,
            ["response_format"] = "pcm",
            ["stream"] = false,
            ["return_timestamps"] = true
        };
        using var response = await _http.PostAsJsonAsync(new Uri(_server, "dev/captioned_speech"), request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Kokoro returned no JSON.");
        var audio = Parse(body);
        AutomatonDebug.Log($"[LIVEVOICE] Kokoro: {audio.Samples.Length / (double)SampleRate:0.00}s of speech, {audio.Words.Count} words, in {(DateTime.UtcNow - started).TotalMilliseconds:0} ms: '{Clip(text)}'");
        return audio;
    }

    internal static SpokenAudio Parse(JsonObject body)
    {
        var pcm = Convert.FromBase64String(body["audio"]?.GetValue<string>() ?? string.Empty);
        var samples = new float[pcm.Length / 2];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8)) / 32768f;
        }

        var words = new List<WordTiming>();
        if (body["timestamps"] is JsonArray stamps)
        {
            foreach (var stamp in stamps.OfType<JsonObject>())
            {
                var word = stamp["word"]?.GetValue<string>() ?? string.Empty;
                var start = stamp["start_time"]?.GetValue<double>() ?? 0;
                var end = stamp["end_time"]?.GetValue<double>() ?? start;
                if (word.Length > 0)
                {
                    words.Add(new WordTiming(word, Math.Max(0, start), Math.Max(0, end)));
                }
            }
        }

        return new SpokenAudio { Samples = samples, SampleRate = SampleRate, Words = words };
    }

    private static string Clip(string text) => text.Length <= 60 ? text : text[..60] + "…";

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// Starts and stops Kokoro-FastAPI (LIVEVOICE.md §2.5) on the detached-process pattern. The venv
/// must have a CUDA torch for a GPU - its own installer silently gave a CPU one in phase 0 - and
/// the card is picked from free memory, as for speech-to-text.
/// </summary>
public sealed class TextToSpeechServer
{
    /// <summary>What Kokoro took on the 3090 in phase 0 (about 1.3 GB), with headroom.</summary>
    public const int NeededMb = 1800;

    private readonly DetachedServer _server;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };

    public TextToSpeechServer(string? stateFolder = null)
    {
        _server = new DetachedServer(string.IsNullOrWhiteSpace(stateFolder)
            ? Path.Combine(AutomatonPaths.HomeDirectory, "voice-servers", "tts")
            : stateFolder);
    }

    public DetachedServer Process => _server;

    public static DetachedServerPlan? Plan(LiveVoiceConfig config, string device, out string problem)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var folder = config.ResolveTtsFolder();
        var python = Path.Combine(folder, ".venv", "Scripts", "python.exe");
        if (!File.Exists(python))
        {
            problem = $"Kokoro-FastAPI is not set up at {folder}: .venv\\Scripts\\python.exe is missing (LIVEVOICE.md §10a).";
            return null;
        }

        if (!File.Exists(Path.Combine(folder, "api", "src", "main.py")))
        {
            problem = $"{folder} does not look like Kokoro-FastAPI: api\\src\\main.py is missing.";
            return null;
        }

        var environment = new Dictionary<string, string>
        {
            ["PYTHONUTF8"] = "1",
            ["PROJECT_ROOT"] = folder,
            ["PYTHONPATH"] = $"{folder};{Path.Combine(folder, "api")}",
            ["MODEL_DIR"] = "src/models",
            ["VOICES_DIR"] = "src/voices/v1_0",
            ["WEB_PLAYER_PATH"] = Path.Combine(folder, "web"),
            ["USE_GPU"] = device == "cpu" ? "false" : "true",
            ["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID"
        };

        var espeak = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "eSpeak NG", "libespeak-ng.dll");
        if (File.Exists(espeak))
        {
            environment["PHONEMIZER_ESPEAK_LIBRARY"] = espeak;
        }

        if (device.StartsWith("cuda:", StringComparison.Ordinal))
        {
            // Kokoro uses "the" GPU; showing it only the chosen card puts it there.
            environment["CUDA_VISIBLE_DEVICES"] = device["cuda:".Length..];
        }

        problem = string.Empty;
        return new DetachedServerPlan
        {
            Name = "text-to-speech server",
            Executable = python,
            Arguments = ["-m", "uvicorn", "api.src.main:app", "--host", "127.0.0.1", "--port", config.TtsPort.ToString(CultureInfo.InvariantCulture)],
            Environment = environment,
            WorkingDirectory = folder,
            Port = config.TtsPort
        };
    }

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

        AutomatonDebug.Log($"[LIVEVOICE] TextToSpeechServer.StartAsync: Entry - startedBy={startedBy}");
        if (await IsReadyAsync(config.TtsPort, cancellationToken).ConfigureAwait(false))
        {
            return (true, "The text-to-speech server is already running.");
        }

        var device = GpuPlacement.Choose(config.TtsDevice, NeededMb, GpuPlacement.Query());
        var plan = Plan(config, device, out var problem);
        if (plan == null)
        {
            AutomatonDebug.LogWarning($"[LIVEVOICE] TextToSpeechServer.StartAsync: Exit - {problem}");
            return (false, problem);
        }

        var (_, message) = _server.Start(plan, startedBy, tieToThisProcess);
        var ready = await _server.WaitUntilReadyAsync(token => IsReadyAsync(config.TtsPort, token), cancellationToken).ConfigureAwait(false);
        AutomatonDebug.Log($"[LIVEVOICE] TextToSpeechServer.StartAsync: Exit - ready={ready} on {device}");
        return ready
            ? (true, $"Kokoro is speaking from {(device == "cpu" ? "the CPU" : device)}.")
            : (false, $"{message} It stopped before it was ready; see {_server.LogFile}.");
    }

    public bool Stop() => _server.Stop();

    /// <summary>GET /health: <c>{"status":"healthy"}</c> once the model is warmed up.</summary>
    public async Task<bool> IsReadyAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync($"http://127.0.0.1:{port}/health", cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode &&
                   (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Contains("healthy", StringComparison.Ordinal);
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
}
