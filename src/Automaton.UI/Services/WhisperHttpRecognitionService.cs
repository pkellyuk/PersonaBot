using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;
using MicrophoneDevice = Automaton.UI.Models.MicrophoneDevice;

#if WINDOWS
using NAudio.Wave;
using System.Speech.Recognition;
#endif

namespace Automaton.UI.Services;

/// <summary>
/// Whisper recognition service using whisper-server HTTP API (OpenAI-compatible).
/// This is the preferred service for local Whisper-based transcription.
/// 
/// To use, start whisper-server first:
///   whisper-server -m models/ggml-base.en.bin -mt n -l en
/// 
/// The server runs on http://localhost:8080 by default.
/// </summary>
public class WhisperHttpRecognitionService : IVoiceRecognitionService
{
    private readonly string _serverUrl;
    private readonly HttpClient _httpClient;
#if WINDOWS
    private WaveInEvent? _waveIn;
    private readonly List<MicrophoneDevice> _availableDevices = new();
    private readonly object _waveInLock = new();
    private readonly Queue<byte[]> _audioBuffer = new(); // Stores COPIED audio chunks (NAudio reuses its buffer)
    private readonly object _bufferLock = new();
#else
    private readonly List<MicrophoneDevice> _availableDevices = new();
#endif
    
    private readonly int _sampleRate = 16000;
    private readonly int _channels = 1;
    
    private bool _isListening;
    private bool _isTranscribing;
    private string? _selectedDeviceId;
    private CancellationTokenSource? _transcriptionCts;
    private Timer? _transcriptionTimer;
    
    // Audio capture settings
    private readonly int _bufferMs = 50; // Capture 50ms chunks for smooth visualization (~20 FPS)
    private readonly int _vadThreshold = 200; // RMS threshold for voice detection (lower for weaker mics)
    private readonly int _silenceTimeoutMs = 2500; // Stop capture after 2.5s of silence
    
    public event EventHandler<string>? TextRecognized;
    public event EventHandler<string>? TextHypothesized;
    public event EventHandler? ListeningStateChanged;
    public event EventHandler<float>? AudioLevelChanged;
    public event EventHandler<string>? VoiceStatusChanged;
    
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
    
    public IReadOnlyList<MicrophoneDevice> AvailableDevices => _availableDevices.AsReadOnly();
    
    public WhisperHttpRecognitionService(string serverUrl = "http://localhost:8080")
    {
        _serverUrl = serverUrl.TrimEnd('/');
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(120) // 2 minutes for whisper processing
        };
        
        LoadDevices();
        
        AutomatonDebug.Log($"[WhisperHttp] Initialized with server: {_serverUrl}");
    }
    
    private void LoadDevices()
    {
        _availableDevices.Clear();
        _availableDevices.Add(new MicrophoneDevice { Id = "default", Name = "Default Microphone" });
        
#if WINDOWS
        try
        {
            int deviceCount = WaveInEvent.DeviceCount;
            AutomatonDebug.Log($"[WhisperHttp] Found {deviceCount} WaveIn devices");
            
            for (int i = 0; i < deviceCount; i++)
            {
                try
                {
                    var capabilities = WaveInEvent.GetCapabilities(i);
                    _availableDevices.Add(new MicrophoneDevice
                    {
                        Id = i.ToString(),
                        Name = capabilities.ProductName
                    });
                    AutomatonDebug.Log($"[WhisperHttp] Device {i}: {capabilities.ProductName}");
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[WhisperHttp] Error getting device {i} info: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] Error loading devices: {ex.Message}");
        }
#endif
    }
    
#if WINDOWS
    private int GetDeviceNumber()
    {
        if (string.IsNullOrEmpty(_selectedDeviceId) || _selectedDeviceId == "default")
        {
            return 0;
        }
        
        if (int.TryParse(_selectedDeviceId, out int deviceNum))
        {
            return deviceNum;
        }
        
        return 0;
    }
    
    private void StartAudioCapture()
    {
        int deviceNum = GetDeviceNumber();
        
        _waveIn = new WaveInEvent
        {
            DeviceNumber = deviceNum,
            WaveFormat = new WaveFormat(_sampleRate, 16, _channels),
            BufferMilliseconds = _bufferMs
        };
        
        _waveIn.DataAvailable += OnDataAvailable;
        _waveIn.RecordingStopped += OnRecordingStopped;
        
        _waveIn.StartRecording();
        AutomatonDebug.Log($"[WhisperHttp] Audio capture started on device {deviceNum}");
    }
    
    private void StopAudioCapture()
    {
        if (_waveIn != null)
        {
            _waveIn.StopRecording();
            _waveIn.DataAvailable -= OnDataAvailable;
            _waveIn.RecordingStopped -= OnRecordingStopped;
            _waveIn.Dispose();
            _waveIn = null;
        }
        
        lock (_bufferLock)
        {
            _audioBuffer.Clear();
        }
        
        AutomatonDebug.Log("[WhisperHttp] Audio capture stopped");
    }
    
    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        // Calculate audio level for visualization
        float max = 0;
        for (int i = 0; i < e.BytesRecorded; i += 2)
        {
            short sample = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8));
            float sample32 = sample / 32768f;
            if (sample32 < 0) sample32 = -sample32;
            if (sample32 > max) max = sample32;
        }
        AudioLevelChanged?.Invoke(this, max);
        
        // VAD - Voice Activity Detection
        float rms = CalculateRms(e.Buffer, e.BytesRecorded);
        
        if (rms > _vadThreshold)
        {
            // Voice detected - COPY the audio buffer immediately.
            // NAudio reuses WaveInEventArgs.Buffer across callbacks, so we must
            // snapshot the data before the next DataAvailable event overwrites it.
            byte[] snapshot = new byte[e.BytesRecorded];
            Buffer.BlockCopy(e.Buffer, 0, snapshot, 0, e.BytesRecorded);
            
            lock (_bufferLock)
            {
                _audioBuffer.Enqueue(snapshot);
            }
            
            // Reset silence timer only if not already transcribing
            // This prevents buffering up audio while transcription is in progress
            if (!_isTranscribing)
            {
                _transcriptionTimer?.Dispose();
                _transcriptionTimer = new Timer(OnSilenceTimeout, null, _silenceTimeoutMs, Timeout.Infinite);
            }
            
            // Report voice detected status (every ~1s to avoid spam)
            if (_audioBuffer.Count == 1)
            {
                VoiceStatusChanged?.Invoke(this, "Voice detected...");
            }
        }
    }
    
    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            AutomatonDebug.Log($"[WhisperHttp] Recording stopped with error: {e.Exception.Message}");
        }
    }
    
    private float CalculateRms(byte[] buffer, int bytesRecorded)
    {
        double sum = 0;
        for (int i = 0; i < bytesRecorded; i += 2)
        {
            short sample = (short)(buffer[i] | (buffer[i + 1] << 8));
            sum += sample * sample;
        }
        return (float)Math.Sqrt(sum / (bytesRecorded / 2));
    }
    
    private void OnSilenceTimeout(object? state)
    {
        // Process buffered audio (already copied in OnDataAvailable)
        Task.Run(async () =>
        {
            List<byte[]> audioChunks;
            lock (_bufferLock)
            {
                audioChunks = _audioBuffer.ToList();
                _audioBuffer.Clear();
            }
            
            if (audioChunks.Count > 0)
            {
                int totalBytes = audioChunks.Sum(c => c.Length);
                double durationMs = (double)totalBytes / (_sampleRate * _channels * 2) * 1000.0;
                AutomatonDebug.Log($"[WhisperHttp] Silence timeout - sending {totalBytes} bytes ({durationMs:F0}ms) for transcription ({audioChunks.Count} chunks)");
                
                VoiceStatusChanged?.Invoke(this, "Sending to processor...");
                await TranscribeAudioAsync(audioChunks);
                VoiceStatusChanged?.Invoke(this, "");
            }
        });
    }
#endif
    
    public void Start()
    {
        if (_isListening) return;
        
        try
        {
#if WINDOWS
            StartAudioCapture();
#endif
            _isListening = true;
            ListeningStateChanged?.Invoke(this, EventArgs.Empty);
            VoiceStatusChanged?.Invoke(this, "Listening...");
            AutomatonDebug.Log("[WhisperHttp] Started listening");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] Error starting: {ex.Message}");
#if WINDOWS
            StopAudioCapture();
#endif
            _isListening = false;
        }
    }
    
    public void Stop()
    {
        if (!_isListening) return;
        
        try
        {
            _isListening = false;
            _transcriptionCts?.Cancel();
            
#if WINDOWS
            StopAudioCapture();
#endif
            VoiceStatusChanged?.Invoke(this, "");
            ListeningStateChanged?.Invoke(this, EventArgs.Empty);
            AutomatonDebug.Log("[WhisperHttp] Stopped listening");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] Error stopping: {ex.Message}");
        }
    }
    
    public void Toggle()
    {
        if (_isListening)
            Stop();
        else
            Start();
    }
    
    public async Task<string?> TranscribeAsync(byte[] audioData)
    {
        if (_isTranscribing)
        {
            AutomatonDebug.Log("[WhisperHttp] Already transcribing, queuing...");
            return null;
        }
        
        _isTranscribing = true;
        
        try
        {
            _transcriptionCts = new CancellationTokenSource();
            
            // Convert raw PCM to WAV
            byte[] wavData = CreateWavFromPcm(audioData);
            
            return await SendToWhisperAsync(wavData);
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.LogWarning("[WhisperHttp] Transcription cancelled");
            return null;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] Transcription error: {ex.Message}");
            return null;
        }
        finally
        {
            _isTranscribing = false;
        }
    }
    
#if WINDOWS
    private async Task TranscribeAudioAsync(List<byte[]> audioChunks)
    {
        if (_isTranscribing || audioChunks.Count == 0) return;
        
        _isTranscribing = true;
        
        try
        {
            // Concatenate all audio chunks
            int totalBytes = 0;
            foreach (var chunk in audioChunks)
            {
                totalBytes += chunk.Length;
            }
            
            byte[] combined = new byte[totalBytes];
            int offset = 0;
            foreach (var chunk in audioChunks)
            {
                Array.Copy(chunk, 0, combined, offset, chunk.Length);
                offset += chunk.Length;
            }
            
            byte[] wavData = CreateWavFromPcm(combined);
            var text = await SendToWhisperAsync(wavData);
            
            AutomatonDebug.Log($"[WhisperHttp] TranscribeAudioAsync got text: '{text ?? "null"}'");
            
            if (!string.IsNullOrWhiteSpace(text))
            {
                // Filter out placeholder text for blank audio
                var cleanText = FilterSoundAnnotations(text.Trim());
                if (string.IsNullOrWhiteSpace(cleanText))
                {
                    AutomatonDebug.Log($"[WhisperHttp] Ignoring - text was only sound annotations");
                }
                else
                {
                    AutomatonDebug.Log($"[WhisperHttp] Invoking TextRecognized event...");
                    TextRecognized?.Invoke(this, cleanText);
                    AutomatonDebug.Log($"[WhisperHttp] TextRecognized event invoked with: '{cleanText}'");
                }
            }
            else
            {
                AutomatonDebug.Log($"[WhisperHttp] Text was null or whitespace, not invoking event");
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] Transcription error: {ex.Message}");
        }
        finally
        {
            _isTranscribing = false;
        }
    }
#endif
    
    private byte[] CreateWavFromPcm(byte[] pcmData)
    {
        using var ms = new MemoryStream();
        
        // WAV header
        int byteRate = _sampleRate * _channels * 2; // 16-bit = 2 bytes per sample
        int blockAlign = _channels * 2;
        
        // RIFF header
        ms.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        ms.Write(BitConverter.GetBytes(36 + pcmData.Length)); // File size - 8
        ms.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        
        // fmt subchunk
        ms.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        ms.Write(BitConverter.GetBytes(16)); // Subchunk1Size for PCM
        ms.Write(BitConverter.GetBytes((short)1)); // AudioFormat (1 = PCM)
        ms.Write(BitConverter.GetBytes((short)_channels)); // NumChannels
        ms.Write(BitConverter.GetBytes(_sampleRate)); // SampleRate
        ms.Write(BitConverter.GetBytes(byteRate)); // ByteRate
        ms.Write(BitConverter.GetBytes((short)blockAlign)); // BlockAlign
        ms.Write(BitConverter.GetBytes((short)16)); // BitsPerSample
        
        // data subchunk
        ms.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        ms.Write(BitConverter.GetBytes(pcmData.Length));
        ms.Write(pcmData);
        
        return ms.ToArray();
    }
    
    /// <summary>
    /// Filters out sound annotations from Whisper transcription.
    /// Removes patterns like [beep], (wind blowing), [laughter], etc.
    /// </summary>
    private static string FilterSoundAnnotations(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;
            
        // Remove patterns like [beep], [BLANK_AUDIO], [laughter], [coughing], etc.
        // Pattern matches [...] with any content inside (word characters, spaces, hyphens)
        var result = System.Text.RegularExpressions.Regex.Replace(
            text, 
            @"\[([^\]]+)\]", 
            " ",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        
        // Remove patterns like (wind blowing), (coughing), (sighing), etc.
        result = System.Text.RegularExpressions.Regex.Replace(
            result,
            @"\(([^\)]+)\)",
            " ",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        
        // Clean up multiple spaces and trim
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\s+", " ").Trim();
        
        return result;
    }
    
    private async Task<string?> SendToWhisperAsync(byte[] wavData)
    {
        try
        {
            AutomatonDebug.Log($"[WhisperHttp] Step 1: Sending {wavData.Length} bytes for transcription...");
            
            AutomatonDebug.Log("[WhisperHttp] Step 2: Creating MultipartFormDataContent...");
            using var content = new MultipartFormDataContent();
            
            AutomatonDebug.Log("[WhisperHttp] Step 3: Creating ByteArrayContent...");
            using var fileContent = new ByteArrayContent(wavData);
            
            AutomatonDebug.Log("[WhisperHttp] Step 4: Setting content type...");
            fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
            
            AutomatonDebug.Log("[WhisperHttp] Step 5: Adding file to content...");
            content.Add(fileContent, "file", "audio.wav");
            
            AutomatonDebug.Log("[WhisperHttp] Step 6: Adding parameters...");
            content.Add(new StringContent("0.0"), "temperature");
            content.Add(new StringContent("json"), "response_format");
            
            AutomatonDebug.Log($"[WhisperHttp] Step 7: Posting to {_serverUrl}/inference...");
            var response = await _httpClient.PostAsync($"{_serverUrl}/inference", content);
            AutomatonDebug.Log($"[WhisperHttp] Step 8: Response received, status: {response.StatusCode}");
            
            var rawResponse = await response.Content.ReadAsStringAsync();
            AutomatonDebug.Log($"[WhisperHttp] Raw response: {rawResponse}");
            
            if (response.IsSuccessStatusCode)
            {
                var options = new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                };
                var result = System.Text.Json.JsonSerializer.Deserialize<WhisperResponse>(rawResponse, options);
                if (result != null && !string.IsNullOrWhiteSpace(result.Text))
                {
                    return result.Text.Trim();
                }
                AutomatonDebug.Log("[WhisperHttp] Deserialization returned null or empty");
                return null;
            }
            else
            {
                AutomatonDebug.Log($"[WhisperHttp] Transcription failed: {response.StatusCode}");
                return null;
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] Transcription error: {ex.Message}");
            AutomatonDebug.Log($"[WhisperHttp] Stack trace: {ex.StackTrace}");
            return null;
        }
    }
    
    public async Task<string?> TranscribeFileAsync(string wavFilePath)
    {
        try
        {
            if (!File.Exists(wavFilePath))
            {
                AutomatonDebug.Log($"[WhisperHttp] File not found: {wavFilePath}");
                return null;
            }
            
            byte[] wavData = await File.ReadAllBytesAsync(wavFilePath);
            
            using var content = new MultipartFormDataContent();
            using var fileContent = new ByteArrayContent(wavData);
            fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
            content.Add(fileContent, "file", Path.GetFileName(wavFilePath));
            content.Add(new StringContent("0.0"), "temperature");
            content.Add(new StringContent("json"), "response_format");
            
            var response = await _httpClient.PostAsync($"{_serverUrl}/inference", content);
            
            var rawResponse = await response.Content.ReadAsStringAsync();
            AutomatonDebug.Log($"[WhisperHttp] File response ({response.StatusCode}): {rawResponse}");
            
            if (response.IsSuccessStatusCode)
            {
                var result = System.Text.Json.JsonSerializer.Deserialize<WhisperResponse>(rawResponse);
                return result?.Text?.Trim();
            }
            else
            {
                AutomatonDebug.Log($"[WhisperHttp] File transcription failed: {response.StatusCode}");
                return null;
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] File transcription error: {ex.Message}");
            return null;
        }
    }
    
    private class WhisperResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("text")]
        public string? Text { get; set; }
    }
    
    /// <summary>
    /// Test method - transcribe the sample JFK audio file to verify server connectivity.
    /// </summary>
    public async Task TestServerAsync()
    {
        AutomatonDebug.Log("[WhisperHttp] Testing server with sample audio...");
        string samplePath = @"C:\Users\developer\dev\whisper.cpp\samples\jfk.wav";
        
        if (File.Exists(samplePath))
        {
            var result = await TranscribeFileAsync(samplePath);
            AutomatonDebug.Log($"[WhisperHttp] Test result: {result ?? "null"}");
        }
        else
        {
            AutomatonDebug.Log($"[WhisperHttp] Sample file not found: {samplePath}");
        }
    }
    
    public void Dispose()
    {
        Stop();
        _transcriptionCts?.Cancel();
        _transcriptionCts?.Dispose();
        _transcriptionTimer?.Dispose();
        _httpClient.Dispose();
#if WINDOWS
        _waveIn?.Dispose();
#endif
    }
}
