#if WINDOWS
using System.Diagnostics;
using System.Text.Json;
using Automaton.Core.Services;
using NAudio.Wave;

namespace Automaton.UI.Services;

internal static class KittenTtsVoices
{
    public const string Default = "Jasper";

    public static IReadOnlyList<string> All { get; } =
        ["Bella", "Jasper", "Luna", "Bruno", "Rosie", "Hugo", "Kiki", "Leo"];

    public static string Normalize(string? voice)
    {
        return All.FirstOrDefault(candidate =>
                   string.Equals(candidate, voice, StringComparison.OrdinalIgnoreCase))
               ?? Default;
    }
}

internal sealed record KittenTtsRuntime(
    string HomeDirectory,
    string PythonExecutable,
    string BridgeScript);

internal static class KittenTtsRuntimeLocator
{
    public static bool TryLocate(out KittenTtsRuntime runtime)
    {
        foreach (var home in GetCandidateHomes())
        {
            var python = Path.Combine(home, ".venv", "Scripts", "python.exe");
            if (!File.Exists(python))
            {
                continue;
            }

            var bridge = LocateBridgeScript();
            if (bridge != null)
            {
                runtime = new KittenTtsRuntime(home, python, bridge);
                return true;
            }
        }

        runtime = null!;
        return false;
    }

    private static IEnumerable<string> GetCandidateHomes()
    {
        var configured = Environment.GetEnvironmentVariable("AUTOMATON_KITTENTTS_HOME");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            yield return Path.GetFullPath(configured);
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            yield return Path.Combine(userProfile, "dev", "KittenTTS");
        }

        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            var directory = new DirectoryInfo(start);
            for (var depth = 0; directory != null && depth < 8; depth++, directory = directory.Parent)
            {
                yield return Path.Combine(directory.FullName, "KittenTTS");
            }
        }
    }

    private static string? LocateBridgeScript()
    {
        var deployed = Path.Combine(AppContext.BaseDirectory, "kittentts_bridge.py");
        if (File.Exists(deployed))
        {
            return deployed;
        }

        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            var directory = new DirectoryInfo(start);
            for (var depth = 0; directory != null && depth < 8; depth++, directory = directory.Parent)
            {
                var source = Path.Combine(directory.FullName, "src", "Automaton.UI", "Services", "kittentts_bridge.py");
                if (File.Exists(source))
                {
                    return source;
                }
            }
        }

        return null;
    }
}

/// <summary>
/// Uses the installed Kitten TTS Python environment for synthesis and NAudio for
/// playback. A persistent bridge keeps the ONNX model warm between utterances.
/// Windows Speech is retained as an utterance-level fallback.
/// </summary>
internal sealed class KittenTextToSpeechService : ITextToSpeechService, ISpeechRenderer, IDisposable
{
    private readonly KittenTtsRuntime _runtime;
    private readonly string _voice;
    private readonly WindowsTextToSpeechService _fallback = new();
    private readonly SemaphoreSlim _speakGate = new(1, 1);
    private readonly object _stateLock = new();

    private Process? _bridge;
    private WasapiPlayer? _waveOut;
    private CancellationTokenSource? _operationCts;
    private bool _isGenerating;
    private bool _disposed;
    private int _isSpeaking;
    private bool _isEnabled = true;
    private float _volume = 1.0f;
    private float _rate = 1.0f;

    public KittenTextToSpeechService(KittenTtsRuntime runtime, string? voice)
    {
        _runtime = runtime;
        _voice = KittenTtsVoices.Normalize(voice);
    }

    public event EventHandler? SpeechCompleted;
    public event EventHandler<string>? ErrorOccurred;

    public bool IsSpeaking => Volatile.Read(ref _isSpeaking) != 0;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            _isEnabled = value;
            _fallback.IsEnabled = value;
        }
    }

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0.0f, 1.0f);
            _fallback.Volume = _volume;
        }
    }

    public float Rate
    {
        get => _rate;
        set
        {
            _rate = Math.Clamp(value, 0.5f, 2.0f);
            _fallback.Rate = _rate;
        }
    }

    public async Task SpeakAsync(string text, CancellationToken cancellationToken = default)
    {
        if (!_isEnabled || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        await _speakGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var outputPath = Path.Combine(Path.GetTempPath(), "Automaton", "tts", $"kitten-{Guid.NewGuid():N}.wav");

        try
        {
            ThrowIfDisposed();
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            Interlocked.Exchange(ref _isSpeaking, 1);

            using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_stateLock)
            {
                _operationCts = operationCts;
                _isGenerating = true;
            }

            await GenerateAsync(text, outputPath, _rate, operationCts.Token).ConfigureAwait(false);

            lock (_stateLock)
            {
                _isGenerating = false;
            }

            await PlayAsync(outputPath, operationCts.Token).ConfigureAwait(false);
            SpeechCompleted?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.Log("[TTS:Kitten] Speech cancelled");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[TTS:Kitten] Synthesis failed; falling back to Windows Speech: {ex.Message}");
            try
            {
                await _fallback.SpeakAsync(text, cancellationToken).ConfigureAwait(false);
                SpeechCompleted?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception fallbackException)
            {
                var message = $"Kitten TTS failed ({ex.Message}); Windows Speech fallback failed ({fallbackException.Message})";
                ErrorOccurred?.Invoke(this, message);
                AutomatonDebug.LogError($"[TTS:Kitten] {message}");
            }
        }
        finally
        {
            lock (_stateLock)
            {
                _operationCts = null;
                _isGenerating = false;
            }

            Interlocked.Exchange(ref _isSpeaking, 0);
            TryDelete(outputPath);
            _speakGate.Release();
        }
    }

    public Task SpeakSsmlAsync(string ssml, CancellationToken cancellationToken = default)
    {
        // Kitten accepts plain text only. Preserve existing SSML behaviour through
        // the built-in engine instead of reading markup aloud.
        return _fallback.SpeakSsmlAsync(ssml, cancellationToken);
    }

    /// <summary>
    /// Renders to bytes for a remote listener. See <see cref="ISpeechRenderer"/>.
    ///
    /// Synthesis already writes a WAV file and then plays it, so this is that same path
    /// without the playback - the local speakers stay silent, which is the point when
    /// the listener is elsewhere.
    /// </summary>
    public async Task<RenderedSpeech?> RenderAsync(string text, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[TTS:Kitten] RenderAsync - entry, chars={text?.Length ?? -1}");

        if (string.IsNullOrWhiteSpace(text))
        {
            AutomatonDebug.LogWarning("[TTS:Kitten] RenderAsync - exit, text is empty");
            return null;
        }

        var outputPath = Path.Combine(Path.GetTempPath(), "Automaton", "tts", $"kitten-remote-{Guid.NewGuid():N}.wav");

        // The same gate as SpeakAsync: one bridge, one utterance at a time. Rendering
        // for a phone while speaking to the room would interleave two requests on it.
        await _speakGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

            await GenerateAsync(text, outputPath, _rate, cancellationToken).ConfigureAwait(false);

            var wav = await File.ReadAllBytesAsync(outputPath, cancellationToken).ConfigureAwait(false);
            if (!WavAudio.TryReadFormat(wav, out var format) || format == null)
            {
                AutomatonDebug.LogError("[TTS:Kitten] RenderAsync - exit, output was not a readable WAV");
                return null;
            }

            AutomatonDebug.Log($"[TTS:Kitten] RenderAsync - exit, wavBytes={wav.Length}, {format.SampleRate}Hz");
            return new RenderedSpeech
            {
                Wav = wav,
                SampleRate = format.SampleRate,
                Channels = format.Channels,
                BitsPerSample = format.BitsPerSample
            };
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.Log("[TTS:Kitten] RenderAsync - cancelled");
            return null;
        }
        catch (Exception ex)
        {
            // Fall back to the Windows engine, which renders too. Losing the voice is
            // better than losing the reply.
            AutomatonDebug.LogWarning($"[TTS:Kitten] RenderAsync - synthesis failed, falling back: {ex.Message}");
            return await _fallback.RenderAsync(text, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(outputPath);
            _speakGate.Release();
        }
    }

    public void Stop()
    {
        Process? bridgeToKill = null;
        WasapiPlayer? waveOut;

        lock (_stateLock)
        {
            _operationCts?.Cancel();
            waveOut = _waveOut;
            if (_isGenerating)
            {
                bridgeToKill = _bridge;
                _bridge = null;
            }
        }

        waveOut?.Stop();
        KillBridge(bridgeToKill);
        _fallback.Stop();
    }

    private async Task GenerateAsync(string text, string outputPath, float speed, CancellationToken cancellationToken)
    {
        var bridge = await EnsureBridgeAsync(cancellationToken).ConfigureAwait(false);
        var requestId = Guid.NewGuid().ToString("N");
        var request = JsonSerializer.Serialize(new
        {
            id = requestId,
            text,
            outputPath,
            voice = _voice,
            speed
        });

        await bridge.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken).ConfigureAwait(false);
        await bridge.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);

        while (true)
        {
            var line = await bridge.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line == null)
            {
                throw new InvalidOperationException("Kitten TTS bridge exited before returning audio.");
            }

            using var response = JsonDocument.Parse(line);
            var root = response.RootElement;
            if (!root.TryGetProperty("id", out var id) || id.GetString() != requestId)
            {
                continue;
            }

            if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                var error = root.TryGetProperty("error", out var errorElement)
                    ? errorElement.GetString()
                    : "unknown bridge error";
                throw new InvalidOperationException(error);
            }

            return;
        }
    }

    private async Task<Process> EnsureBridgeAsync(CancellationToken cancellationToken)
    {
        Process? existing;
        lock (_stateLock)
        {
            existing = _bridge;
            try
            {
                if (existing is { HasExited: false })
                {
                    return existing;
                }
            }
            catch (InvalidOperationException)
            {
                // A concurrently stopped bridge is replaced below.
            }

            _bridge = null;
        }

        KillBridge(existing);

        var startInfo = new ProcessStartInfo
        {
            FileName = _runtime.PythonExecutable,
            WorkingDirectory = _runtime.HomeDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-u");
        startInfo.ArgumentList.Add(_runtime.BridgeScript);

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        startInfo.Environment["HF_HUB_OFFLINE"] = "1";
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Could not start the Kitten TTS Python runtime.");
        }

        // The bridge is a long-lived Python process; it dies with us however we die.
        ChildProcessJob.Shared.TryAssign(process);

        lock (_stateLock)
        {
            _bridge = process;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    AutomatonDebug.Log($"[TTS:Kitten] {line}");
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // Expected when Stop tears down a bridge that is still draining logs.
            }
        });

        try
        {
            var readyLine = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (readyLine == null)
            {
                var exitCode = process.HasExited ? process.ExitCode.ToString() : "unknown";
                throw new InvalidOperationException($"Kitten TTS bridge failed during startup (exit code {exitCode}).");
            }

            using var ready = JsonDocument.Parse(readyLine);
            var root = ready.RootElement;
            if (!root.TryGetProperty("status", out var status) || status.GetString() != "ready")
            {
                var error = root.TryGetProperty("error", out var errorElement)
                    ? errorElement.GetString()
                    : readyLine;
                throw new InvalidOperationException($"Kitten TTS bridge was not ready: {error}");
            }
        }
        catch
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_bridge, process))
                {
                    _bridge = null;
                }
            }

            KillBridge(process);
            throw;
        }

        return process;
    }

    private async Task PlayAsync(string path, CancellationToken cancellationToken)
    {
        using var reader = new AudioFileSource(path, _volume);
        using var output = new WasapiPlayerBuilder().Build();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        output.PlaybackStopped += (_, args) =>
        {
            if (args.Exception != null)
            {
                completion.TrySetException(args.Exception);
            }
            else
            {
                completion.TrySetResult();
            }
        };
        output.Init(reader.WaveProvider);

        lock (_stateLock)
        {
            _waveOut = output;
        }

        using var registration = cancellationToken.Register(output.Stop);
        cancellationToken.ThrowIfCancellationRequested();
        output.Play();
        await completion.Task.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_stateLock)
        {
            if (ReferenceEquals(_waveOut, output))
            {
                _waveOut = null;
            }
        }
    }

    private static void KillBridge(Process? process)
    {
        if (process == null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[TTS:Kitten] Could not stop bridge: {ex.Message}");
        }
        finally
        {
            process.Dispose();
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[TTS:Kitten] Could not remove temporary audio: {ex.Message}");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();

        Process? bridge;
        lock (_stateLock)
        {
            bridge = _bridge;
            _bridge = null;
        }

        KillBridge(bridge);
    }
}
#endif
