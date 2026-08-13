using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;

#if WINDOWS
using System.Speech.Recognition;
using NAudio.Wave;
#endif

namespace Automaton.UI.Services;

/// <summary>
/// Available speech-to-text providers. Whisper is the only one - the Windows Speech,
/// Vosk, Google Cloud and Azure implementations were unreachable from the UI and have
/// been removed.
/// </summary>
public enum SpeechToTextProvider
{
    /// <summary>
    /// Whisper via a local whisper-server (see start-whisper.cmd).
    ///
    /// The value is pinned to 4, the ordinal Whisper had when the other four
    /// providers still existed. Settings are persisted as JSON with no string-enum
    /// converter, so this is stored as a bare integer - renumbering it would make
    /// every saved setting point at a provider that no longer exists.
    /// </summary>
    Whisper = 4
}

/// <summary>
/// Provider information for UI display.
/// </summary>
public class SpeechToTextProviderInfo
{
    public SpeechToTextProvider Provider { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>
    /// The providers offered in Settings. Whisper is the only one; the list shape is
    /// kept so adding a second provider stays a one-line change.
    /// </summary>
    public static SpeechToTextProviderInfo[] GetAllProviders()
    {
        return new[]
        {
            new SpeechToTextProviderInfo
            {
                Provider = SpeechToTextProvider.Whisper,
                Name = "Whisper (Offline)",
                Description = "OpenAI Whisper via local whisper-server"
            }
        };
    }
}

public interface IVoiceRecognitionService
{
    event EventHandler<string>? TextRecognized;
    event EventHandler<string>? TextHypothesized;
    event EventHandler? ListeningStateChanged;
    event EventHandler<float>? AudioLevelChanged;
    /// <summary>
    /// Fires when the voice status changes (e.g., "Listening...", "Voice detected...", "Sending to processor...", etc.)
    /// </summary>
    event EventHandler<string>? VoiceStatusChanged;

    /// <summary>
    /// Fires when the speaker has been silent long enough to be considered finished,
    /// and all speech captured up to that point has been transcribed and delivered.
    /// Consumers use this to auto-submit dictated input. Providers that cannot
    /// determine this simply never raise it.
    /// </summary>
    event EventHandler? SpeechEndedAfterSilence;
    bool IsListening { get; }
    string? SelectedDeviceId { get; set; }
    IReadOnlyList<Models.MicrophoneDevice> AvailableDevices { get; }
    void Start();
    void Stop();
    void Toggle();
}

/// <summary>
/// Stub implementation for non-Windows platforms (Android, etc.)
/// </summary>
public class StubVoiceRecognitionService : IVoiceRecognitionService
{
    private bool _isListening;
    private readonly List<Models.MicrophoneDevice> _availableDevices = new();

    public event EventHandler<string>? TextRecognized;
    public event EventHandler<string>? TextHypothesized;
    public event EventHandler? ListeningStateChanged;
    public event EventHandler<float>? AudioLevelChanged;
    public event EventHandler<string>? VoiceStatusChanged;
    public event EventHandler? SpeechEndedAfterSilence;

    public bool IsListening => _isListening;

    public string? SelectedDeviceId { get; set; }
    
    public IReadOnlyList<Models.MicrophoneDevice> AvailableDevices => _availableDevices.AsReadOnly();

    public StubVoiceRecognitionService()
    {
        _availableDevices.Add(new Models.MicrophoneDevice { Id = "default", Name = "Default Microphone" });
    }

    public void Start() 
    { 
        _isListening = true;
        ListeningStateChanged?.Invoke(this, EventArgs.Empty);
    }
    
    public void Stop() 
    { 
        _isListening = false;
        AudioLevelChanged?.Invoke(this, 0f);
        ListeningStateChanged?.Invoke(this, EventArgs.Empty);
    }
    
    public void Toggle() => Start();
}

/// <summary>
/// Creates the voice recognition service. There is one provider (Whisper); the
/// factory survives because it is where the provider's options live and where a
/// second provider would slot in.
/// </summary>
public static class VoiceRecognitionServiceFactory
{
    public static SpeechToTextProvider CurrentProvider { get; private set; } = SpeechToTextProvider.Whisper;

    /// <summary>
    /// Options applied to Whisper services created by this factory.
    /// Set from saved settings before calling Create.
    /// </summary>
    public static WhisperOptions WhisperOptions { get; private set; } = new();

    public static void SetWhisperOptions(WhisperOptions options)
    {
        if (options == null)
        {
            AutomatonDebug.LogWarning("[VoiceRecognition] SetWhisperOptions called with null - keeping existing options");
            return;
        }

        WhisperOptions = options;
        AutomatonDebug.Log($"[VoiceRecognition] Whisper options set - url: {options.ServerUrl}, " +
                           $"sensitivity: {options.VadSensitivity:F2}, silence: {options.SilenceTimeoutMs}ms, " +
                           $"minSpeech: {options.MinSpeechMs}ms");
    }

    public static void SetProvider(SpeechToTextProvider provider)
    {
        CurrentProvider = provider;
        AutomatonDebug.Log($"[VoiceRecognition] Provider set to: {provider}");
    }

    public static IVoiceRecognitionService Create()
    {
        return Create(CurrentProvider);
    }

    public static IVoiceRecognitionService Create(SpeechToTextProvider provider)
    {
        CurrentProvider = provider;

#if WINDOWS
        try
        {
            AutomatonDebug.Log("[VoiceRecognition] Using Whisper HTTP Service");
            return new WhisperHttpRecognitionService(WhisperOptions);
        }
        catch (Exception ex)
        {
            // Deliberately no substitute recogniser. Quietly swapping in a different
            // engine hides the failure and changes recognition behaviour under the
            // user; the stub is inert, so the microphone is visibly dead instead.
            AutomatonDebug.LogError($"[VoiceRecognition] Failed to create Whisper service: {ex.Message}");
            return new StubVoiceRecognitionService();
        }
#else
        return new StubVoiceRecognitionService();
#endif
    }
}

// ============================================
// TEXT-TO-SPEECH (TTS) SERVICES
// ============================================

/// <summary>
/// Available text-to-speech providers.
/// </summary>
public enum TextToSpeechProvider
{
    /// <summary>
    /// Windows built-in Speech Synthesis. Value 0, matching the ordinal it already
    /// had - settings persist enums as bare integers.
    /// </summary>
    WindowsSpeech = 0,

    /// <summary>
    /// Local Kitten TTS runtime. Value 1 is new; Windows remains value 0 so existing
    /// persisted settings retain their meaning.
    /// </summary>
    KittenTts = 1
}

/// <summary>
/// Provider information for TTS UI display
/// </summary>
public class TextToSpeechProviderInfo
{
    public TextToSpeechProvider Provider { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    public static TextToSpeechProviderInfo[] GetAllProviders()
    {
        return new[]
        {
            new TextToSpeechProviderInfo
            {
                Provider = TextToSpeechProvider.WindowsSpeech,
                Name = "Windows Speech",
                Description = "Built-in Windows speech synthesis (no setup required)"
            },
            new TextToSpeechProviderInfo
            {
                Provider = TextToSpeechProvider.KittenTts,
                Name = "Kitten TTS",
                Description = "Local neural speech synthesis (falls back to Windows Speech if unavailable)"
            }
        };
    }
}

public interface ITextToSpeechService
{
    event EventHandler? SpeechCompleted;
    event EventHandler<string>? ErrorOccurred;
    bool IsSpeaking { get; }
    bool IsEnabled { get; set; }
    float Volume { get; set; } // 0.0 to 1.0
    float Rate { get; set; } // 0.5 to 2.0 (1.0 is normal)
    Task SpeakAsync(string text, CancellationToken cancellationToken = default);
    Task SpeakSsmlAsync(string ssml, CancellationToken cancellationToken = default);
    void Stop();
}

#if WINDOWS
public class WindowsTextToSpeechService : ITextToSpeechService, ISpeechRenderer
{
    private System.Speech.Synthesis.SpeechSynthesizer? _synthesizer;
    private bool _isEnabled = true;
    private CancellationTokenSource? _currentCts;

    /// <summary>Completed by OnSpeakCompleted so SpeakAsync can await the real end of speech.</summary>
    private TaskCompletionSource<bool>? _speakCompletion;
    
    public event EventHandler? SpeechCompleted;
    public event EventHandler<string>? ErrorOccurred;
    
    public bool IsSpeaking => _synthesizer?.State == System.Speech.Synthesis.SynthesizerState.Speaking;
    
    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }
    
    public float Volume
    {
        get => _synthesizer?.Volume ?? 100;
        set
        {
            if (_synthesizer != null)
                _synthesizer.Volume = (int)Math.Clamp(value * 100, 0, 100);
        }
    }
    
    public float Rate
    {
        get => _synthesizer?.Rate ?? 0;
        set
        {
            if (_synthesizer != null)
                _synthesizer.Rate = (int)Math.Clamp(value * 10 - 10, -10, 10);
        }
    }
    
    public WindowsTextToSpeechService()
    {
        try
        {
            AutomatonDebug.Log("[TTS] Creating SpeechSynthesizer...");
            _synthesizer = new System.Speech.Synthesis.SpeechSynthesizer();
            _synthesizer.SpeakCompleted += OnSpeakCompleted;
            
            // Explicitly set output to default audio device
            _synthesizer.SetOutputToDefaultAudioDevice();
            AutomatonDebug.Log("[TTS] Set output to default audio device");
            
            AutomatonDebug.Log("[TTS] Windows Speech Synthesis initialized");
            
            // List available voices
            AutomatonDebug.Log("[TTS] Available voices:");
            foreach (var voice in _synthesizer.GetInstalledVoices())
            {
                if (voice.Enabled)
                {
                    Console.WriteLine($"  - {voice.VoiceInfo.Name} ({voice.VoiceInfo.Culture})");
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[TTS] Failed to initialize Windows Speech Synthesis: {ex.Message}");
            AutomatonDebug.Log($"[TTS] Stack trace: {ex.StackTrace}");
            _synthesizer = null;
        }
    }
    
    private void OnSpeakCompleted(object? sender, System.Speech.Synthesis.SpeakCompletedEventArgs e)
    {
        AutomatonDebug.Log($"[TTS] SpeakCompleted - cancelled: {e?.Cancelled}, error: {e?.Error?.Message ?? "none"}");

        // Hand the result to whoever is awaiting SpeakAsync before announcing
        // completion, so the awaiter resumes even if a handler throws.
        var completion = Interlocked.Exchange(ref _speakCompletion, null);
        completion?.TrySetResult(true);

        SpeechCompleted?.Invoke(this, EventArgs.Empty);
    }

    public async Task SpeakAsync(string text, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[TTS] SpeakAsync - entry, enabled: {_isEnabled}, synthesizer: {_synthesizer != null}");

        if (_synthesizer == null)
        {
            AutomatonDebug.Log("[TTS] SpeakAsync - exit, synthesizer is null");
            return;
        }

        if (!_isEnabled)
        {
            AutomatonDebug.Log("[TTS] SpeakAsync - exit, TTS is disabled");
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            AutomatonDebug.Log("[TTS] SpeakAsync - exit, text is empty");
            return;
        }

        // Stop any current speech before starting new speech.
        Stop();

        _currentCts?.Dispose();
        _currentCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _speakCompletion, completion);

        try
        {
            var displayText = text.Length > 100 ? text.Substring(0, 100) + "..." : text;
            AutomatonDebug.Log($"[TTS] Speaking ({text.Length} chars): {displayText}");

            // SpeakAsync rather than the synchronous Speak: only the async form
            // raises SpeakCompleted, and only it can be interrupted by
            // SpeakAsyncCancelAll. With the synchronous call, Stop() could not
            // interrupt a long reading and SpeechCompleted never fired, leaving
            // the speaking indicator stuck on.
            _synthesizer.SpeakAsync(text);

            using (_currentCts.Token.Register(() => completion.TrySetResult(false)))
            {
                await completion.Task;
            }

            AutomatonDebug.Log("[TTS] SpeakAsync - exit, speech finished");
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.LogWarning("[TTS] SpeakAsync - cancelled");
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke(this, ex.Message);
            AutomatonDebug.LogError($"[TTS] SpeakAsync - error: {ex.Message}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _speakCompletion, null, completion);
        }
    }
    
    public async Task SpeakSsmlAsync(string ssml, CancellationToken cancellationToken = default)
    {
        if (_synthesizer == null || !_isEnabled)
        {
            AutomatonDebug.Log("[TTS] Not available or disabled");
            return;
        }
        
        if (string.IsNullOrWhiteSpace(ssml))
        {
            return;
        }
        
        Stop();
        
        _currentCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        
        try
        {
            AutomatonDebug.Log("[TTS] Speaking SSML...");
            
            await Task.Run(() =>
            {
                try
                {
                    _synthesizer.SpeakSsml(ssml);
                }
                catch (Exception ex)
                {
                    ErrorOccurred?.Invoke(this, ex.Message);
                    AutomatonDebug.LogError($"[TTS] Error speaking SSML: {ex.Message}");
                }
            }, _currentCts.Token);
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.LogWarning("[TTS] SSML speech cancelled");
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke(this, ex.Message);
            AutomatonDebug.LogError($"[TTS] SSML Error: {ex.Message}");
        }
    }
    
    public void Stop()
    {
        try
        {
            _synthesizer?.SpeakAsyncCancelAll();

            // Release any awaiting SpeakAsync. SpeakAsyncCancelAll does raise
            // SpeakCompleted with Cancelled set, but completing here as well makes
            // the await safe even if that event is missed.
            var completion = Interlocked.Exchange(ref _speakCompletion, null);
            completion?.TrySetResult(false);

            _currentCts?.Cancel();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[TTS] Error stopping: {ex.Message}");
        }
    }

    /// <summary>
    /// Renders to bytes for a remote listener. See <see cref="ISpeechRenderer"/>.
    /// </summary>
    public Task<RenderedSpeech?> RenderAsync(string text, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[TTS] RenderAsync - entry, chars={text?.Length ?? -1}");

        if (string.IsNullOrWhiteSpace(text))
        {
            AutomatonDebug.LogWarning("[TTS] RenderAsync - exit, text is empty");
            return Task.FromResult<RenderedSpeech?>(null);
        }

        return Task.Run<RenderedSpeech?>(() =>
        {
            try
            {
                // A synthesizer of its own, deliberately: the shared one is bound to the
                // default audio device, and repointing it at a stream would silence the
                // desk speakers mid-sentence for whoever is sitting here.
                using var stream = new MemoryStream();
                using var synthesizer = new System.Speech.Synthesis.SpeechSynthesizer();

                var format = new System.Speech.AudioFormat.SpeechAudioFormatInfo(
                    DirectorAudioFormats.SampleRate,
                    System.Speech.AudioFormat.AudioBitsPerSample.Sixteen,
                    System.Speech.AudioFormat.AudioChannel.Mono);

                // SetOutputToAudioStream writes headerless PCM in exactly the format
                // asked for, which is why the WAV container is added afterwards;
                // SetOutputToWaveStream would produce a header but in the voice's own
                // format, leaving the receiver to guess.
                synthesizer.SetOutputToAudioStream(stream, format);
                synthesizer.Rate = _synthesizer?.Rate ?? 0;
                synthesizer.Volume = _synthesizer?.Volume ?? 100;
                synthesizer.Speak(text);
                synthesizer.SetOutputToNull();

                var pcm = stream.ToArray();
                if (pcm.Length == 0)
                {
                    AutomatonDebug.LogWarning("[TTS] RenderAsync - exit, engine produced no audio");
                    return null;
                }

                var wav = WavAudio.WriteWav(pcm, DirectorAudioFormats.SampleRate, 1, 16);
                AutomatonDebug.Log($"[TTS] RenderAsync - exit, wavBytes={wav.Length}");

                return new RenderedSpeech
                {
                    Wav = wav,
                    SampleRate = DirectorAudioFormats.SampleRate,
                    Channels = 1,
                    BitsPerSample = 16
                };
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[TTS] RenderAsync - failed: {ex.Message}");
                return null;
            }
        }, cancellationToken);
    }
}
#endif

public class StubTextToSpeechService : ITextToSpeechService
{
    public event EventHandler? SpeechCompleted;
    public event EventHandler<string>? ErrorOccurred;
    public bool IsSpeaking => false;
    public bool IsEnabled { get; set; } = false;
    public float Volume { get; set; }
    public float Rate { get; set; }
    
    public Task SpeakAsync(string text, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log("[TTS] Stub - not speaking");
        return Task.CompletedTask;
    }
    
    public Task SpeakSsmlAsync(string ssml, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log("[TTS] Stub - not speaking SSML");
        return Task.CompletedTask;
    }
    
    public void Stop()
    {
        AutomatonDebug.Log("[TTS] Stub - stopped");
    }
}

/// <summary>
/// Factory to create the appropriate TTS service
/// </summary>
public static class TextToSpeechServiceFactory
{
    public static TextToSpeechProvider CurrentProvider { get; private set; } = TextToSpeechProvider.WindowsSpeech;
    
    public static void SetProvider(TextToSpeechProvider provider)
    {
        CurrentProvider = provider;
        AutomatonDebug.Log($"[TTS] Provider set to: {provider}");
    }
    
    public static ITextToSpeechService Create()
    {
        return Create(CurrentProvider);
    }
    
    public static ITextToSpeechService Create(TextToSpeechProvider provider, string? kittenVoice = null)
    {
        CurrentProvider = provider;

#if WINDOWS
        if (provider == TextToSpeechProvider.KittenTts)
        {
            if (KittenTtsRuntimeLocator.TryLocate(out var runtime))
            {
                AutomatonDebug.Log($"[TTS] Using Kitten TTS runtime at {runtime.HomeDirectory}");
                return new KittenTextToSpeechService(runtime, kittenVoice);
            }

            AutomatonDebug.LogWarning("[TTS] Kitten TTS was selected but its local runtime was not found; using Windows Speech");
        }

        AutomatonDebug.Log("[TTS] Using Windows Speech Synthesis");
        return new WindowsTextToSpeechService();
#else
        return new StubTextToSpeechService();
#endif
    }
}
