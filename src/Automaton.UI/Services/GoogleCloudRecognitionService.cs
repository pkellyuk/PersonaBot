using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;

#if WINDOWS
using NAudio.Wave;

namespace Automaton.UI.Services;

public class GoogleCloudRecognitionService : IVoiceRecognitionService
{
    private bool _isListening;
    private string? _selectedDeviceId;
    private readonly List<Models.MicrophoneDevice> _availableDevices = new();
    private WaveInEvent? _waveIn;
    private readonly object _waveInLock = new object();
    private bool _disposed;
    
    // Google Cloud credentials
    private string? _apiKey;
    private bool _usingApiKey;
    private const string ApiKeyEnvVar = "GOOGLE_CLOUD_SPEECH_API_KEY";
    
    // For streaming recognition simulation (Google Cloud uses gRPC)
    private readonly Queue<string> _transcriptionQueue = new();
    private readonly object _queueLock = new object();
    private string _currentHypothesis = "";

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

    public GoogleCloudRecognitionService()
    {
        // Load API key from environment or settings
        _apiKey = Environment.GetEnvironmentVariable(ApiKeyEnvVar);
        _usingApiKey = !string.IsNullOrEmpty(_apiKey);
        
        LoadDevices();
        
        if (_usingApiKey)
        {
            AutomatonDebug.Log("[GoogleCloud] Using API key from environment");
        }
        else
        {
            AutomatonDebug.Log("[GoogleCloud] No API key found. Set GOOGLE_CLOUD_SPEECH_API_KEY environment variable.");
            AutomatonDebug.Log("[GoogleCloud] Or configure in settings. Recognition will be simulated.");
        }
    }

    public void SetApiKey(string apiKey)
    {
        _apiKey = apiKey;
        _usingApiKey = !string.IsNullOrEmpty(apiKey);
        if (_usingApiKey)
        {
            Environment.SetEnvironmentVariable(ApiKeyEnvVar, apiKey);
            AutomatonDebug.Log("[GoogleCloud] API key configured");
        }
    }

    private void LoadDevices()
    {
        _availableDevices.Clear();
        _availableDevices.Add(new Models.MicrophoneDevice { Id = "default", Name = "Default Microphone" });
        
        try
        {
            int deviceCount = WaveInEvent.DeviceCount;
            AutomatonDebug.Log($"[GoogleCloud] Found {deviceCount} WaveIn devices");
            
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
                }
                catch (Exception ex) { AutomatonDebug.LogError("Exception in LoadDevices(): " + ex.Message + ex.InnerException + ex.StackTrace); }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[GoogleCloud] Error loading devices: {ex.Message}");
        }
    }

    private int GetDeviceNumber()
    {
        if (string.IsNullOrEmpty(_selectedDeviceId) || _selectedDeviceId == "default")
            return 0;
        return int.TryParse(_selectedDeviceId, out int num) ? num : 0;
    }

    public void Start()
    {
        if (_isListening || _disposed) return;

        if (!_usingApiKey)
        {
            AutomatonDebug.Log("[GoogleCloud] No API key configured - running in demo mode");
        }

        try
        {
            StartAudioCapture();
            _isListening = true;
            ListeningStateChanged?.Invoke(this, EventArgs.Empty);
            AutomatonDebug.Log("[GoogleCloud] Started listening");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[GoogleCloud] Error starting: {ex.Message}");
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
                    WaveFormat = new WaveFormat(16000, 16, 1), // 16kHz, 16-bit, mono (required by Google)
                    BufferMilliseconds = 100
                };
                
                _waveIn.DataAvailable += OnWaveDataAvailable;
                _waveIn.RecordingStopped += OnRecordingStopped;
                _waveIn.StartRecording();
                AutomatonDebug.Log($"[GoogleCloud] Audio capture started on device {deviceNum}");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[GoogleCloud] Error starting audio capture: {ex.Message}");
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
            catch (Exception ex) { AutomatonDebug.LogError("Exception in StopAudioCapture(): " + ex.Message + ex.InnerException + ex.StackTrace); }
            finally
            {
                _waveIn = null;
            }
        }
    }

    private void OnWaveDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0 || _disposed) return;
        
        try
        {
            // Calculate audio level
            float sum = 0;
            int sampleCount = e.BytesRecorded / 2;
            
            for (int i = 0; i < e.BytesRecorded; i += 2)
            {
                short sample = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8));
                float normalizedSample = sample / 32768f;
                sum += normalizedSample * normalizedSample;
            }
            
            float rms = (float)Math.Sqrt(sum / sampleCount);
            float dbLevel = 20 * (float)Math.Log10(Math.Max(rms, 0.00001f));
            float normalizedLevel = Math.Clamp((dbLevel + 60) / 60, 0f, 1f);
            AudioLevelChanged?.Invoke(this, normalizedLevel);
            
            // Check for speech activity (simple amplitude threshold)
            float avgAmplitude = (float)Math.Sqrt(sum / sampleCount);
            bool hasSpeech = avgAmplitude > 0.05f; // 5% threshold
            
            if (hasSpeech)
            {
                // In demo mode, we would simulate transcription based on audio characteristics
                // Real implementation would use Google Cloud Speech-to-Text API
                if (!_usingApiKey)
                {
                    SimulateDemoTranscription(avgAmplitude);
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[GoogleCloud] Processing error: {ex.Message}");
        }
    }

    private void SimulateDemoTranscription(float amplitude)
    {
        // This is a demo mode - no real transcription without API key
        // In production, you would integrate with Google Cloud Speech-to-Text API
        
        // For demo, we could show audio level changes
        // Real integration would require:
        // 1. Setting up Google Cloud project
        // 2. Enabling Speech-to-Text API
        // 3. Getting an API key or service account credentials
        // 4. Using Google.Cloud.Speech library for .NET
        
        // Placeholder for demo - no actual transcription
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
            AutomatonDebug.Log($"[GoogleCloud] Recording stopped with error: {e.Exception.Message}");
    }

    public void Stop()
    {
        if (!_isListening) return;

        try
        {
            StopAudioCapture();
            
            _isListening = false;
            AudioLevelChanged?.Invoke(this, 0f);
            ListeningStateChanged?.Invoke(this, EventArgs.Empty);
            AutomatonDebug.Log("[GoogleCloud] Stopped listening");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[GoogleCloud] Error stopping: {ex.Message}");
        }
    }

    public void Toggle()
    {
        if (_isListening) Stop();
        else Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
#else
namespace Automaton.UI.Services;

// Stub for non-Windows
public class GoogleCloudRecognitionService : IVoiceRecognitionService
{
    private bool _isListening;
    private string? _selectedDeviceId;
    private readonly List<Models.MicrophoneDevice> _availableDevices = new();

    public event EventHandler<string>? TextRecognized;
    public event EventHandler<string>? TextHypothesized;
    public event EventHandler? ListeningStateChanged;
    public event EventHandler<float>? AudioLevelChanged;
    public event EventHandler<string>? VoiceStatusChanged;
    public event EventHandler? SpeechEndedAfterSilence;
    
    public bool IsListening => _isListening;
    public string? SelectedDeviceId { get => _selectedDeviceId; set => _selectedDeviceId = value; }
    public IReadOnlyList<Models.MicrophoneDevice> AvailableDevices => _availableDevices.AsReadOnly();
    
    public GoogleCloudRecognitionService()
    {
        _availableDevices.Add(new Models.MicrophoneDevice { Id = "default", Name = "Default Microphone" });
    }
    
    public void SetApiKey(string apiKey) { }
    public void Start() { _isListening = true; ListeningStateChanged?.Invoke(this, EventArgs.Empty); }
    public void Stop() { _isListening = false; AudioLevelChanged?.Invoke(this, 0f); ListeningStateChanged?.Invoke(this, EventArgs.Empty); }
    public void Toggle() { if (_isListening) Stop(); else Start(); }
    public void Dispose() { }
}
#endif
