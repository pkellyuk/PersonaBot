using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;

#if WINDOWS
using System.Speech.Recognition;
using NAudio.Wave;
#endif

namespace Automaton.UI.Services;

/// <summary>
/// Available speech-to-text providers
/// </summary>
public enum SpeechToTextProvider
{
    /// <summary>
    /// Windows built-in Speech Recognition
    /// </summary>
    WindowsSpeech,
    
    /// <summary>
    /// Vosk offline speech recognition (requires model download)
    /// </summary>
    Vosk,
    
    /// <summary>
    /// Google Cloud Speech-to-Text (requires API key)
    /// </summary>
    GoogleCloud,
    
    /// <summary>
    /// Azure Speech Services (requires API key)
    /// </summary>
    AzureSpeech,
    
    /// <summary>
    /// Whisper-based recognition (requires local model)
    /// </summary>
    Whisper
}

/// <summary>
/// Provider information for UI display
/// </summary>
public class SpeechToTextProviderInfo
{
    public SpeechToTextProvider Provider { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool RequiresApiKey { get; set; }
    public bool RequiresDownload { get; set; }
    
    /// <summary>
    /// URL to download the model from
    /// </summary>
    public string? ModelDownloadUrl { get; set; }
    
    /// <summary>
    /// Expected size of the model in bytes
    /// </summary>
    public long ModelSizeBytes { get; set; }
    
    /// <summary>
    /// Display-friendly model size (e.g., "45MB")
    /// </summary>
    public string ModelSizeDisplay => FormatSize(ModelSizeBytes);
    
    private static string FormatSize(long bytes)
    {
        string[] suffixes = { "B", "KB", "MB", "GB" };
        int i = 0;
        double size = bytes;
        while (size >= 1024 && i < suffixes.Length - 1)
        {
            size /= 1024;
            i++;
        }
        return $"{size:F1} {suffixes[i]}";
    }
    
    public static SpeechToTextProviderInfo[] GetAllProviders()
    {
        // Simplified: only Whisper is available in the UI.
        // Other providers (WindowsSpeech, Vosk, GoogleCloud, AzureSpeech)
        // are kept in the codebase for future use but hidden from the list.
        return new[]
        {
            // new SpeechToTextProviderInfo
            // {
            //     Provider = SpeechToTextProvider.WindowsSpeech,
            //     Name = "Windows Speech",
            //     Description = "Built-in Windows speech recognition (no setup required)",
            //     RequiresApiKey = false,
            //     RequiresDownload = false
            // },
            // new SpeechToTextProviderInfo
            // {
            //     Provider = SpeechToTextProvider.Vosk,
            //     Name = "Vosk (Offline)",
            //     Description = "Free offline recognition - download model required",
            //     RequiresApiKey = false,
            //     RequiresDownload = true,
            //     ModelDownloadUrl = "https://alphacephei.com/vosk/models/vosk-model-small-en-us-0.15.zip",
            //     ModelSizeBytes = 45 * 1024 * 1024 // ~45MB
            // },
            // new SpeechToTextProviderInfo
            // {
            //     Provider = SpeechToTextProvider.GoogleCloud,
            //     Name = "Google Cloud Speech",
            //     Description = "Cloud-based recognition - requires API key",
            //     RequiresApiKey = true,
            //     RequiresDownload = false
            // },
            // new SpeechToTextProviderInfo
            // {
            //     Provider = SpeechToTextProvider.AzureSpeech,
            //     Name = "Azure Speech",
            //     Description = "Microsoft Azure Speech Services - requires API key",
            //     RequiresApiKey = true,
            //     RequiresDownload = false
            // },
            new SpeechToTextProviderInfo
            {
                Provider = SpeechToTextProvider.Whisper,
                Name = "Whisper (Offline)",
                Description = "OpenAI Whisper via local whisper-server",
                RequiresApiKey = false,
                RequiresDownload = false, // Model already downloaded
                ModelDownloadUrl = null,
                ModelSizeBytes = 0 // Not needed - already downloaded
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

#if WINDOWS
public class WindowsVoiceRecognitionService : IVoiceRecognitionService
{
    private SpeechRecognitionEngine? _recognizer;
    private bool _isListening;
    private string? _selectedDeviceId;
    private readonly List<Models.MicrophoneDevice> _availableDevices = new();
    
    // NAudio for real-time audio capture
    private WaveInEvent? _waveIn;
    private readonly object _waveInLock = new object();

    public event EventHandler<string>? TextRecognized;
    public event EventHandler<string>? TextHypothesized;
    public event EventHandler? ListeningStateChanged;
    public event EventHandler<float>? AudioLevelChanged;
    public event EventHandler<string>? VoiceStatusChanged;
    public event EventHandler? SpeechEndedAfterSilence;

    public bool IsListening => _isListening;
    
    public string? SelectedDeviceId
    {
        get => _selectedDeviceId;
        set
        {
            _selectedDeviceId = value;
            if (_isListening)
            {
                Stop();
                Start();
            }
        }
    }
    
    public IReadOnlyList<Models.MicrophoneDevice> AvailableDevices => _availableDevices.AsReadOnly();

    public WindowsVoiceRecognitionService()
    {
        LoadDevices();
    }

    private void LoadDevices()
    {
        _availableDevices.Clear();
        
        // Add default option first
        _availableDevices.Add(new Models.MicrophoneDevice { Id = "default", Name = "Default Microphone" });
        
        try
        {
            // Use NAudio to enumerate all WaveIn input devices (microphones)
            int deviceCount = WaveInEvent.DeviceCount;
            AutomatonDebug.Log($"[VoiceRecognition] Found {deviceCount} WaveIn devices");
            
            for (int i = 0; i < deviceCount; i++)
            {
                try
                {
                    var capabilities = WaveInEvent.GetCapabilities(i);
                    _availableDevices.Add(new Models.MicrophoneDevice
                    {
                        Id = i.ToString(),
                        Name = capabilities.ProductName
                    });
                    AutomatonDebug.Log($"[VoiceRecognition] Device {i}: {capabilities.ProductName}");
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[VoiceRecognition] Error getting device {i} info: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[VoiceRecognition] Error loading devices: {ex.Message}");
        }
    }

    private int GetDeviceNumber()
    {
        if (string.IsNullOrEmpty(_selectedDeviceId) || _selectedDeviceId == "default")
        {
            return 0; // Default device
        }
        
        if (int.TryParse(_selectedDeviceId, out int deviceNum))
        {
            return deviceNum;
        }
        
        return 0; // Fallback to default
    }

    public void Start()
    {
        if (_isListening) return;

        try
        {
            // Start audio capture first for visualization
            StartAudioCapture();
            
            // Set up speech recognition
            _recognizer = new SpeechRecognitionEngine();
            _recognizer.LoadGrammar(new DictationGrammar());
            
            // Set up event handlers
            _recognizer.SpeechRecognized += OnSpeechRecognized;
            _recognizer.SpeechHypothesized += OnSpeechHypothesized;
            _recognizer.RecognizerUpdateReached += OnRecognizerUpdateReached;
            
            // Configure audio input - use the default device for speech recognition
            // (NAudio captures on the selected device separately)
            _recognizer.SetInputToDefaultAudioDevice();
            
            // Start recognition in multiple mode for continuous dictation
            _recognizer.RecognizeAsync(RecognizeMode.Multiple);
            
            _isListening = true;
            ListeningStateChanged?.Invoke(this, EventArgs.Empty);
            
            AutomatonDebug.Log("[VoiceRecognition] Started listening");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[VoiceRecognition] Error starting: {ex.Message}");
            StopAudioCapture();
            _isListening = false;
        }
    }

    private void StartAudioCapture()
    {
        lock (_waveInLock)
        {
            if (_waveIn != null) return;
            
            try
            {
                int deviceNum = GetDeviceNumber();
                _waveIn = new WaveInEvent
                {
                    DeviceNumber = deviceNum,
                    WaveFormat = new WaveFormat(16000, 1), // 16kHz mono
                    BufferMilliseconds = 50 // 50ms buffer for ~20 updates per second
                };
                
                _waveIn.DataAvailable += OnWaveDataAvailable;
                _waveIn.RecordingStopped += OnRecordingStopped;
                _waveIn.StartRecording();
                
                AutomatonDebug.Log($"[VoiceRecognition] Audio capture started on device {deviceNum}");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[VoiceRecognition] Error starting audio capture: {ex.Message}");
                _waveIn?.Dispose();
                _waveIn = null;
            }
        }
    }

    private void StopAudioCapture()
    {
        lock (_waveInLock)
        {
            if (_waveIn == null) return;
            
            try
            {
                _waveIn.StopRecording();
                _waveIn.DataAvailable -= OnWaveDataAvailable;
                _waveIn.RecordingStopped -= OnRecordingStopped;
                _waveIn.Dispose();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[VoiceRecognition] Error stopping audio capture: {ex.Message}");
            }
            finally
            {
                _waveIn = null;
            }
        }
    }

    private void OnWaveDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0) return;
        
        // Calculate RMS (Root Mean Square) for audio level
        float sum = 0;
        int sampleCount = e.BytesRecorded / 2; // 16-bit samples
        
        for (int i = 0; i < e.BytesRecorded; i += 2)
        {
            // Convert bytes to short (little-endian)
            short sample = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8));
            float normalizedSample = sample / 32768f;
            sum += normalizedSample * normalizedSample;
        }
        
        float rms = (float)Math.Sqrt(sum / sampleCount);
        
        // Convert to dB-like scale and normalize to 0-1
        // RMS of 0 = -60dB (silent), RMS of 1 = 0dB (max)
        float dbLevel = 20 * (float)Math.Log10(Math.Max(rms, 0.00001f));
        float normalizedLevel = Math.Clamp((dbLevel + 60) / 60, 0f, 1f);
        
        AudioLevelChanged?.Invoke(this, normalizedLevel);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            AutomatonDebug.LogError($"[VoiceRecognition] Recording stopped with error: {e.Exception.Message}");
        }
    }

    public void Stop()
    {
        if (!_isListening) return;

        try
        {
            // Stop speech recognition first
            if (_recognizer != null)
            {
                _recognizer.RecognizeAsyncCancel();
                _recognizer.SpeechRecognized -= OnSpeechRecognized;
                _recognizer.SpeechHypothesized -= OnSpeechHypothesized;
                _recognizer.RecognizerUpdateReached -= OnRecognizerUpdateReached;
                _recognizer.Dispose();
                _recognizer = null;
            }
            
            // Stop audio capture
            StopAudioCapture();
            
            _isListening = false;
            AudioLevelChanged?.Invoke(this, 0f);
            ListeningStateChanged?.Invoke(this, EventArgs.Empty);
            
            AutomatonDebug.Log("[VoiceRecognition] Stopped listening");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[VoiceRecognition] Error stopping: {ex.Message}");
        }
    }

    public void Toggle()
    {
        if (_isListening)
            Stop();
        else
            Start();
    }

    private void OnSpeechRecognized(object? sender, SpeechRecognizedEventArgs e)
    {
        // Accept recognition if confidence is above 20% (lowered from 30%)
        // Also accept partial matches with slightly lower threshold
        if (e.Result.Confidence >= 0.2)
        {
            AutomatonDebug.Log($"[VoiceRecognition] Recognized: '{e.Result.Text}' (confidence: {e.Result.Confidence:P0})");
            TextRecognized?.Invoke(this, e.Result.Text);
        }
        else
        {
            AutomatonDebug.LogWarning($"[VoiceRecognition] Rejected low confidence: '{e.Result.Text}' ({e.Result.Confidence:P0})");
        }
    }

    private void OnSpeechHypothesized(object? sender, SpeechHypothesizedEventArgs e)
    {
        // Fire hypothesized text - this provides real-time partial results
        // Only fire if there's actual text and confidence is decent
        if (!string.IsNullOrWhiteSpace(e.Result.Text) && e.Result.Confidence >= 0.1)
        {
            AutomatonDebug.Log($"[VoiceRecognition] Hypothesized: '{e.Result.Text}' (confidence: {e.Result.Confidence:P0})");
            TextHypothesized?.Invoke(this, e.Result.Text);
        }
    }

    private void OnRecognizerUpdateReached(object? sender, RecognizerUpdateReachedEventArgs e)
    {
        // This is called periodically - we could use this to restart recognition if needed
        AutomatonDebug.Log("[VoiceRecognition] Recognizer update reached");
    }
}
#endif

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
/// Factory to create the appropriate voice recognition service for the platform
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
        AutomatonDebug.LogWarning($"[VoiceRecognition] Provider set to: {provider}");
    }
    
    public static IVoiceRecognitionService Create()
    {
        return Create(CurrentProvider);
    }
    
    public static IVoiceRecognitionService Create(SpeechToTextProvider provider)
    {
        CurrentProvider = provider;
        
#if WINDOWS
        switch (provider)
        {
            case SpeechToTextProvider.WindowsSpeech:
                AutomatonDebug.Log("[VoiceRecognition] Using Windows Speech Recognition");
                return new WindowsVoiceRecognitionService();
                
            case SpeechToTextProvider.Vosk:
                try
                {
                    AutomatonDebug.Log("[VoiceRecognition] Using Vosk");
                    return new VoskRecognitionService();
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[VoiceRecognition] Failed to create Vosk service: {ex.Message}");
                    AutomatonDebug.Log("[VoiceRecognition] Falling back to Windows Speech");
                    return new WindowsVoiceRecognitionService();
                }
                
            case SpeechToTextProvider.GoogleCloud:
                AutomatonDebug.Log("[VoiceRecognition] Using Google Cloud Speech");
                return new GoogleCloudRecognitionService();
                
            case SpeechToTextProvider.AzureSpeech:
                // Azure not implemented yet
                AutomatonDebug.Log("[VoiceRecognition] Azure Speech not implemented - using Windows Speech");
                return new WindowsVoiceRecognitionService();
                
            case SpeechToTextProvider.Whisper:
                try
                {
                    AutomatonDebug.Log("[VoiceRecognition] Using Whisper HTTP Service");
                    // Note: the CLI service is not used as a fallback - it has no audio
                    // capture of its own, so falling back to it yields a silently dead
                    // microphone. If whisper-server is down, that must surface as an error.
                    return new WhisperHttpRecognitionService(WhisperOptions);
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[VoiceRecognition] Failed to create Whisper service: {ex.Message}");
                    AutomatonDebug.Log("[VoiceRecognition] Falling back to Windows Speech");
                    return new WindowsVoiceRecognitionService();
                }
                
            default:
                return new WindowsVoiceRecognitionService();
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
/// Available text-to-speech providers
/// </summary>
public enum TextToSpeechProvider
{
    /// <summary>
    /// Windows built-in Speech Synthesis
    /// </summary>
    WindowsSpeech,
    
    /// <summary>
    /// Google Cloud Text-to-Speech (requires API key)
    /// </summary>
    GoogleCloud,
    
    /// <summary>
    /// Azure Speech Services (requires API key)
    /// </summary>
    AzureSpeech,
    
    /// <summary>
    /// ElevenLabs API (requires API key)
    /// </summary>
    ElevenLabs
}

/// <summary>
/// Provider information for TTS UI display
/// </summary>
public class TextToSpeechProviderInfo
{
    public TextToSpeechProvider Provider { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool RequiresApiKey { get; set; }
    public bool IsCloudProvider { get; set; }
    
    public static TextToSpeechProviderInfo[] GetAllProviders()
    {
        return new[]
        {
            new TextToSpeechProviderInfo
            {
                Provider = TextToSpeechProvider.WindowsSpeech,
                Name = "Windows Speech",
                Description = "Built-in Windows speech synthesis (no setup required)",
                RequiresApiKey = false,
                IsCloudProvider = false
            },
            new TextToSpeechProviderInfo
            {
                Provider = TextToSpeechProvider.GoogleCloud,
                Name = "Google Cloud TTS",
                Description = "Cloud-based TTS with neural voices - requires API key",
                RequiresApiKey = true,
                IsCloudProvider = true
            },
            new TextToSpeechProviderInfo
            {
                Provider = TextToSpeechProvider.AzureSpeech,
                Name = "Azure Speech",
                Description = "Microsoft Azure TTS with neural voices - requires API key",
                RequiresApiKey = true,
                IsCloudProvider = true
            },
            new TextToSpeechProviderInfo
            {
                Provider = TextToSpeechProvider.ElevenLabs,
                Name = "ElevenLabs",
                Description = "AI-powered TTS with realistic voices - requires API key",
                RequiresApiKey = true,
                IsCloudProvider = true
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
public class WindowsTextToSpeechService : ITextToSpeechService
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
    
    public static ITextToSpeechService Create(TextToSpeechProvider provider)
    {
        CurrentProvider = provider;
        
#if WINDOWS
        switch (provider)
        {
            case TextToSpeechProvider.WindowsSpeech:
                AutomatonDebug.Log("[TTS] Using Windows Speech Synthesis");
                return new WindowsTextToSpeechService();
                
            case TextToSpeechProvider.GoogleCloud:
                AutomatonDebug.Log("[TTS] Google Cloud TTS not implemented - using Windows Speech");
                return new WindowsTextToSpeechService();
                
            case TextToSpeechProvider.AzureSpeech:
                AutomatonDebug.Log("[TTS] Azure TTS not implemented - using Windows Speech");
                return new WindowsTextToSpeechService();
                
            case TextToSpeechProvider.ElevenLabs:
                AutomatonDebug.Log("[TTS] ElevenLabs not implemented - using Windows Speech");
                return new WindowsTextToSpeechService();
                
            default:
                return new WindowsTextToSpeechService();
        }
#else
        return new StubTextToSpeechService();
#endif
    }
}
