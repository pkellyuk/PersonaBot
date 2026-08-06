using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Automaton.Core.Services;

#if WINDOWS
using NAudioWave = NAudio.Wave;

namespace Automaton.UI.Services
{
    /// <summary>
    /// Vosk native bindings via P/Invoke
    /// </summary>
    internal static class VoskDll
    {
        private static bool _loaded;
        private static string? _dllPath;
        
        public static bool Load(string modelPath)
        {
            if (_loaded) return true;
            
            var possiblePaths = new[]
            {
                Path.Combine(modelPath, "vosk.dll"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vosk.dll"),
                "vosk.dll"
            };
            
            foreach (var path in possiblePaths)
            {
                if (File.Exists(path))
                {
                    _dllPath = path;
                    break;
                }
            }
            
            _loaded = _dllPath != null;
            return _loaded;
        }
        
        public static IntPtr CreateModel(string modelPath)
        {
            if (!_loaded) throw new InvalidOperationException("Vosk DLL not loaded");
            return vosk_model_new(modelPath);
        }
        
        public static IntPtr CreateRecognizer(IntPtr model, float sampleRate)
        {
            if (!_loaded) throw new InvalidOperationException("Vosk DLL not loaded");
            return vosk_recognizer_new(model, sampleRate);
        }
        
        public static int AcceptWaveform(IntPtr recognizer, byte[] data, int length)
        {
            if (!_loaded) throw new InvalidOperationException("Vosk DLL not loaded");
            return vosk_recognizer_accept_waveform(recognizer, data, length);
        }
        
        public static string Result(IntPtr recognizer)
        {
            if (!_loaded) throw new InvalidOperationException("Vosk DLL not loaded");
            var ptr = vosk_recognizer_result(recognizer);
            return Marshal.PtrToStringAnsi(ptr) ?? "";
        }
        
        public static string PartialResult(IntPtr recognizer)
        {
            if (!_loaded) throw new InvalidOperationException("Vosk DLL not loaded");
            var ptr = vosk_recognizer_partial_result(recognizer);
            return Marshal.PtrToStringAnsi(ptr) ?? "";
        }
        
        public static string FinalResult(IntPtr recognizer)
        {
            if (!_loaded) throw new InvalidOperationException("Vosk DLL not loaded");
            var ptr = vosk_recognizer_final_result(recognizer);
            return Marshal.PtrToStringAnsi(ptr) ?? "";
        }
        
        public static void FreeRecognizer(IntPtr recognizer)
        {
            if (!_loaded || recognizer == IntPtr.Zero) return;
            vosk_recognizer_free(recognizer);
        }
        
        public static void FreeModel(IntPtr model)
        {
            if (!_loaded || model == IntPtr.Zero) return;
            vosk_model_free(model);
        }
        
        [DllImport("vosk.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr vosk_model_new(string modelPath);
        
        [DllImport("vosk.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void vosk_model_free(IntPtr model);
        
        [DllImport("vosk.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr vosk_recognizer_new(IntPtr model, float sampleRate);
        
        [DllImport("vosk.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void vosk_recognizer_free(IntPtr recognizer);
        
        [DllImport("vosk.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int vosk_recognizer_accept_waveform(IntPtr recognizer, byte[] data, int len);
        
        [DllImport("vosk.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr vosk_recognizer_result(IntPtr recognizer);
        
        [DllImport("vosk.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr vosk_recognizer_partial_result(IntPtr recognizer);
        
        [DllImport("vosk.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr vosk_recognizer_final_result(IntPtr recognizer);
    }

    public class VoskRecognitionService : IVoiceRecognitionService
    {
        private bool _isListening;
        private string? _selectedDeviceId;
        private readonly List<Models.MicrophoneDevice> _availableDevices = new();
        private NAudioWave.WaveInEvent? _waveIn;
        private readonly object _waveInLock = new object();
        private IntPtr _model = IntPtr.Zero;
        private IntPtr _recognizer = IntPtr.Zero;
        private bool _disposed;
        
        private static string ModelPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Automaton", "vosk-model-small-en-us-0.15");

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

        public VoskRecognitionService()
        {
            LoadDevices();
            InitializeVosk();
        }

        private void InitializeVosk()
        {
            try
            {
                var modelDir = ModelPath;
                
                if (!Directory.Exists(modelDir))
                {
                    // Don't show messages here - only when user tries to use Vosk
                    Directory.CreateDirectory(modelDir);
                    return;
                }
                
                var dllPath = Path.Combine(modelDir, "vosk.dll");
                if (File.Exists(dllPath))
                {
                    VoskDll.Load(modelDir);
                    
                    try
                    {
                        _model = VoskDll.CreateModel(modelDir);
                    }
                    catch (Exception ex)
                    {
                        // Only log if user actually tries to use Vosk
                        AutomatonDebug.LogError($"[Vosk] Failed to load model: {ex.Message}");
                    }
                }
                // Don't show DLL not found message - Vosk is optional
            }
            catch (Exception ex)
            {
                // Only log initialization failures if user tries to use Vosk
                AutomatonDebug.LogError("Exception in InitializeVosk(): " + ex.Message + ex.InnerException + ex.StackTrace);
            }
        }

        private void LoadDevices()
        {
            _availableDevices.Clear();
            _availableDevices.Add(new Models.MicrophoneDevice { Id = "default", Name = "Default Microphone" });
            
            try
            {
                int deviceCount = NAudioWave.WaveInEvent.DeviceCount;
                AutomatonDebug.Log($"[Vosk] Found {deviceCount} WaveIn devices");
                
                for (int i = 0; i < deviceCount; i++)
                {
                    try
                    {
                        var capabilities = NAudioWave.WaveInEvent.GetCapabilities(i);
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
                AutomatonDebug.LogError($"[Vosk] Error loading devices: {ex.Message}");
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

            if (_model == IntPtr.Zero)
            {
                AutomatonDebug.Log("[Vosk] Model not loaded. Go to Settings > Speech-to-Text to download the Vosk model.");
                return;
            }

            try
            {
                _recognizer = VoskDll.CreateRecognizer(_model, 16000.0f);
                if (_recognizer == IntPtr.Zero)
                {
                    AutomatonDebug.Log("[Vosk] Failed to create recognizer");
                    return;
                }
                
                StartAudioCapture();
                _isListening = true;
                ListeningStateChanged?.Invoke(this, EventArgs.Empty);
                AutomatonDebug.Log("[Vosk] Started listening");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[Vosk] Error starting: {ex.Message}");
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
                    _waveIn = new NAudioWave.WaveInEvent
                    {
                        DeviceNumber = deviceNum,
                        WaveFormat = new NAudioWave.WaveFormat(16000, 16, 1),
                        BufferMilliseconds = 100
                    };
                    
                    _waveIn.DataAvailable += OnWaveDataAvailable;
                    _waveIn.RecordingStopped += OnRecordingStopped;
                    _waveIn.StartRecording();
                    AutomatonDebug.Log($"[Vosk] Audio capture started on device {deviceNum}");
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[Vosk] Error starting audio capture: {ex.Message}");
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

        private void OnWaveDataAvailable(object? sender, NAudioWave.WaveInEventArgs e)
        {
            if (e.BytesRecorded == 0 || _recognizer == IntPtr.Zero || _disposed) return;
            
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
                
                // Feed audio to Vosk
                int result = VoskDll.AcceptWaveform(_recognizer, e.Buffer, e.BytesRecorded);
                
                if (result == 1)
                {
                    var jsonResult = VoskDll.Result(_recognizer);
                    var text = ExtractText(jsonResult);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        AutomatonDebug.Log($"[Vosk] Recognized: '{text}'");
                        TextRecognized?.Invoke(this, text);
                    }
                }
                else
                {
                    var partialJson = VoskDll.PartialResult(_recognizer);
                    var partialText = ExtractPartialText(partialJson);
                    if (!string.IsNullOrWhiteSpace(partialText))
                    {
                        TextHypothesized?.Invoke(this, partialText);
                    }
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[Vosk] Recognition error: {ex.Message}");
            }
        }
        
        private string ExtractText(string json)
        {
            try
            {
                int textIndex = json.IndexOf("\"text\"");
                if (textIndex < 0) return "";
                
                int colonIndex = json.IndexOf(':', textIndex);
                if (colonIndex < 0) return "";
                
                int startQuote = json.IndexOf('"', colonIndex + 1);
                if (startQuote < 0) return "";
                
                int endQuote = json.IndexOf('"', startQuote + 1);
                if (endQuote < 0) return "";
                
                return json.Substring(startQuote + 1, endQuote - startQuote - 1);
            }
            catch
            {
                return "";
            }
        }
        
        private string ExtractPartialText(string json)
        {
            try
            {
                int partialIndex = json.IndexOf("\"partial\"");
                if (partialIndex < 0) return "";
                
                int colonIndex = json.IndexOf(':', partialIndex);
                if (colonIndex < 0) return "";
                
                int startQuote = json.IndexOf('"', colonIndex + 1);
                if (startQuote < 0) return "";
                
                int endQuote = json.IndexOf('"', startQuote + 1);
                if (endQuote < 0) return "";
                
                return json.Substring(startQuote + 1, endQuote - startQuote - 1);
            }
            catch
            {
                return "";
            }
        }

        private void OnRecordingStopped(object? sender, NAudioWave.StoppedEventArgs e)
        {
            if (e.Exception != null)
                AutomatonDebug.Log($"[Vosk] Recording stopped with error: {e.Exception.Message}");
        }

        public void Stop()
        {
            if (!_isListening) return;

            try
            {
                StopAudioCapture();
                
                if (_recognizer != IntPtr.Zero)
                {
                    try
                    {
                        var finalResult = VoskDll.FinalResult(_recognizer);
                        var text = ExtractText(finalResult);
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            TextRecognized?.Invoke(this, text);
                        }
                    }
                    catch (Exception ex) { AutomatonDebug.LogError("Exception in Stop(): " + ex.Message + ex.InnerException + ex.StackTrace); }
                    
                    VoskDll.FreeRecognizer(_recognizer);
                    _recognizer = IntPtr.Zero;
                }
                
                _isListening = false;
                AudioLevelChanged?.Invoke(this, 0f);
                ListeningStateChanged?.Invoke(this, EventArgs.Empty);
                AutomatonDebug.Log("[Vosk] Stopped listening");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[Vosk] Error stopping: {ex.Message}");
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
            
            if (_model != IntPtr.Zero)
            {
                VoskDll.FreeModel(_model);
                _model = IntPtr.Zero;
            }
        }
    }
}
#endif
