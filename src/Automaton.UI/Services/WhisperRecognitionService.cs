using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;

namespace Automaton.UI.Services;

public class WhisperCliRecognitionService : IVoiceRecognitionService
{
    private readonly string _whisperCliPath;
    private readonly string _modelPath;
    private Process? _currentProcess;
    
    public event EventHandler<string>? TextRecognized;
    public event EventHandler<string>? TextHypothesized;
    public event EventHandler? ListeningStateChanged;
    public event EventHandler<float>? AudioLevelChanged;
    public event EventHandler<string>? VoiceStatusChanged;
    public event EventHandler? SpeechEndedAfterSilence;
    
    public bool IsListening { get; private set; }
    
    public string? SelectedDeviceId { get; set; }
    
    public IReadOnlyList<Models.MicrophoneDevice> AvailableDevices { get; } = new List<Models.MicrophoneDevice>();
    
    public WhisperCliRecognitionService(
        string whisperCliPath = @"C:\Users\YourName\dev\whisper.cpp\build\bin\Release\whisper-cli.exe",
        string modelPath = @"D:\AI Models\Whisper\ggml-base.en.bin")
    {
        _whisperCliPath = whisperCliPath;
        _modelPath = modelPath;
        
        if (!File.Exists(_whisperCliPath))
            throw new FileNotFoundException($"Whisper CLI not found: {_whisperCliPath}");
        if (!File.Exists(_modelPath))
            throw new FileNotFoundException($"Whisper model not found: {_modelPath}");
    }
    
    public void Start()
    {
        IsListening = true;
        ListeningStateChanged?.Invoke(this, EventArgs.Empty);
        AutomatonDebug.Log("[Whisper] Started (VAD mode - waiting for speech)");
    }
    
    public void Stop()
    {
        IsListening = false;
        ListeningStateChanged?.Invoke(this, EventArgs.Empty);
        _currentProcess?.Kill();
        AutomatonDebug.Log("[Whisper] Stopped");
    }
    
    public void Toggle()
    {
        if (IsListening)
            Stop();
        else
            Start();
    }
    
    public void SetDevice(string deviceId)
    {
        SelectedDeviceId = deviceId;
        AutomatonDebug.Log($"[Whisper] Device set to: {deviceId}");
    }
    
    public async Task<bool> InitializeAsync()
    {
        try
        {
            // Check if whisper-cli exists
            if (!File.Exists(_whisperCliPath))
            {
                AutomatonDebug.Log($"[Whisper] CLI not found: {_whisperCliPath}");
                return false;
            }
            
            // Check if model exists
            if (!File.Exists(_modelPath))
            {
                AutomatonDebug.Log($"[Whisper] Model not found: {_modelPath}");
                return false;
            }
            
            AutomatonDebug.Log("[Whisper] Initialized successfully");
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[Whisper] Initialization failed: {ex.Message}");
            return false;
        }
    }
    
    public async void ProcessAudioFile(string audioFilePath)
    {
        if (!File.Exists(audioFilePath))
        {
            AutomatonDebug.Log($"[Whisper] Audio file not found: {audioFilePath}");
            return;
        }
        
        try
        {
            AutomatonDebug.Log($"[Whisper] Processing: {audioFilePath}");
            
            var startInfo = new ProcessStartInfo
            {
                FileName = _whisperCliPath,
                Arguments = $"-m \"{_modelPath}\" -f \"{audioFilePath}\" -nt -np",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            
            _currentProcess = Process.Start(startInfo);
            if (_currentProcess == null)
            {
                AutomatonDebug.Log("[Whisper] Failed to start process");
                return;
            }
            
            var output = await _currentProcess.StandardOutput.ReadToEndAsync();
            var error = await _currentProcess.StandardError.ReadToEndAsync();
            
            await _currentProcess.WaitForExitAsync();
            
            if (!string.IsNullOrWhiteSpace(output))
            {
                var text = output.Trim();
                AutomatonDebug.Log($"[Whisper] Recognized: {text}");
                TextRecognized?.Invoke(this, text);
            }
            else if (!string.IsNullOrWhiteSpace(error))
            {
                AutomatonDebug.LogError($"[Whisper] Error: {error}");
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[Whisper] Error: {ex.Message}");
        }
    }
    
    public void Dispose()
    {
        _currentProcess?.Kill();
        _currentProcess?.Dispose();
        _currentProcess = null;
    }
}
