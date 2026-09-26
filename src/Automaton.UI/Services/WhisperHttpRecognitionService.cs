using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Automaton.Core.Services;
using MicrophoneDevice = Automaton.UI.Models.MicrophoneDevice;

#if WINDOWS
using NAudio.CoreAudioApi;
using NAudio.Wave;
#endif

namespace Automaton.UI.Services;

/// <summary>
/// Tunable options for the Whisper HTTP recognition pipeline.
/// Defaults are chosen to work with whisper-server started by start-whisper.cmd.
/// </summary>
public class WhisperOptions
{
    /// <summary>
    /// Default whisper-server address. Port 8081 rather than whisper.cpp's own
    /// default of 8080, which llama-server occupies. On Windows both processes can
    /// bind 8080 simultaneously (0.0.0.0 vs 127.0.0.1) and whichever wins a given
    /// request is a race - transcription then silently POSTs audio to the LLM
    /// server and gets back a 401, which surfaces as "recognition stopped working".
    /// </summary>
    public const string DefaultServerUrl = "http://localhost:8081";

    /// <summary>Base URL of whisper-server (no trailing slash required).</summary>
    public string ServerUrl { get; set; } = DefaultServerUrl;

    /// <summary>
    /// Voice detection sensitivity, 0.0 (least sensitive) to 1.0 (most sensitive).
    /// Maps to a multiple of the measured noise floor - higher sensitivity means a
    /// lower trigger threshold, so quieter speech starts a capture.
    /// </summary>
    public double VadSensitivity { get; set; } = 0.5;

    /// <summary>Milliseconds of trailing silence that ends an utterance.</summary>
    public int SilenceTimeoutMs { get; set; } = 900;

    /// <summary>
    /// Minimum voiced duration (ms) required before audio is sent for transcription.
    /// Fragments shorter than this are discarded - Whisper hallucinates on them.
    /// </summary>
    public int MinSpeechMs { get; set; } = 400;

    /// <summary>Hard cap on a single utterance (ms) before it is flushed.</summary>
    public int MaxUtteranceMs { get; set; } = 30000;

    /// <summary>Language hint sent to the server. Null or empty omits the field.</summary>
    public string? Language { get; set; } = "en";

    /// <summary>
    /// Initial prompt used to prime the decoder with domain vocabulary.
    /// Significantly improves proper nouns and jargon.
    /// </summary>
    public string? Prompt { get; set; }

    /// <summary>Normalise captured audio to a consistent peak level before sending.</summary>
    public bool NormaliseAudio { get; set; } = true;

    /// <summary>
    /// Raise SpeechEndedAfterSilence once the speaker has paused for
    /// AutoSubmitSilenceMs, so dictated input can be submitted automatically.
    /// </summary>
    public bool AutoSubmitOnSilence { get; set; } = true;

    /// <summary>
    /// Pause length (ms) that counts as "finished speaking". Measured from the last
    /// voiced audio, not from when transcription returned, so the wait the user
    /// experiences is this value regardless of how long the server takes.
    /// </summary>
    public int AutoSubmitSilenceMs { get; set; } = 2000;
}

/// <summary>
/// Whisper recognition service using whisper-server HTTP API.
///
/// Capture pipeline:
///   microphone -> 50ms chunks -> pre-roll ring buffer
///     -> [speech onset detected] -> continuous capture of EVERY chunk
///     -> [trailing silence] -> normalise -> WAV -> transcription queue -> server
///
/// The capture is deliberately continuous once triggered. Gating individual chunks
/// on level would splice out word onsets, unvoiced consonants and inter-word gaps,
/// which destroys recognition accuracy.
///
/// To use, start whisper-server first (see start-whisper.cmd).
/// </summary>
public class WhisperHttpRecognitionService : IVoiceRecognitionService, ICaptureGating, IAudioTranscriber, IDisposable
{
    private readonly WhisperOptions _options;
    private readonly string _serverUrl;
    private readonly HttpClient _httpClient;
    private readonly List<MicrophoneDevice> _availableDevices = new();

    private const int SampleRate = 16000;
    private const int Channels = 1;
    private const int BytesPerSample = 2;
    private const int ChunkMs = 50;

    /// <summary>Audio retained before speech onset so the first syllable is not clipped.</summary>
    private const int PreRollMs = 500;

    /// <summary>Consecutive above-threshold audio required to declare speech onset.</summary>
    private const int OnsetMs = 100;

    /// <summary>Duration of the initial noise-floor measurement.</summary>
    private const int CalibrationMs = 750;

    /// <summary>
    /// Absolute bounds on the computed trigger threshold, in int16 RMS units.
    /// The upper bound matters: without it a noisy calibration window produces a
    /// threshold that normal speech can never reach, and capture stops working
    /// permanently with no way to recover.
    /// </summary>
    private const float MinTriggerThreshold = 60f;
    private const float MaxTriggerThreshold = 1200f;

    /// <summary>How often to log the idle level/threshold comparison.</summary>
    private const int IdleDiagnosticIntervalMs = 3000;

    /// <summary>
    /// How long to listen before concluding the microphone is producing nothing at
    /// all, and the peak RMS below which that conclusion is drawn. A device can be
    /// "Active" to Windows - even be the system default - and still deliver digital
    /// silence, e.g. a powered-off or muted headset. Without this check that is
    /// indistinguishable from the user simply not speaking.
    /// </summary>
    private const int SilenceWatchdogMs = 4000;
    private const float SilenceWatchdogRms = 10f;

    /// <summary>Utterances shorter than this are padded with silence before sending.</summary>
    private const int PadToMs = 1000;

    /// <summary>
    /// Barge-in detection while capture is suspended (see <see cref="ICaptureGating"/>).
    /// The ordinary speech threshold alone cannot distinguish a nearby user from the
    /// app's own voice leaking from the speakers. Once playback first becomes audible,
    /// sample its microphone leakage for a short warm-up and require an interruption
    /// to be markedly louder than both that observed level and the ordinary trigger.
    /// This is deliberately conservative: the opening fraction of a sentence cannot
    /// be interrupted, but the Director no longer treats its own sustained speech as
    /// an interruption merely because the speakers are loud.
    /// </summary>
    private const float BargeInThresholdMultiplier = 2.5f;
    private const float BargeInPlaybackMultiplier = 1.5f;
    private const int BargeInPlaybackWarmupMs = 600;
    // People naturally speak over the end of another speaker for a moment. Requiring
    // a longer, continuous run keeps that overlap conversational and reserves an
    // actual cut-off for someone clearly taking the floor.
    private const int BargeInSustainMs = 2000;

    private bool _isListening;
    private string? _selectedDeviceId;
    private bool _disposed;

#if WINDOWS
    private WasapiRecorder? _recorder;

    /// <summary>
    /// WASAPI delivers a packet every ~10 ms; the VAD, calibration and barge-in are tuned for
    /// <see cref="ChunkMs"/> chunks, so packets are gathered to that size before processing.
    /// Touched only on the capture thread.
    /// </summary>
    private readonly MemoryStream _pendingChunk = new();
    private readonly object _captureLock = new();

    // Pre-roll ring buffer of chunks captured while idle.
    private readonly Queue<byte[]> _preRoll = new();
    private int _preRollBytes;

    // Utterance being accumulated once speech onset fires.
    private readonly List<byte[]> _utterance = new();
    private int _utteranceBytes;
    private int _voicedMs;
    private int _trailingSilenceMs;
    private int _onsetRunMs;
    private bool _inSpeech;

    // Noise-floor calibration state.
    private readonly List<float> _calibrationSamples = new();
    private bool _isCalibrated;
    private float _triggerThreshold;
    private float _noiseFloor;
    private int _idleDiagnosticAccumMs;

    // Silence watchdog state.
    private int _listeningMs;
    private float _maxRmsObserved;
    private bool _silenceWarningIssued;

    // Auto-submit state. _silenceSinceVoiceMs accrues on every non-voiced chunk
    // regardless of capture state, so it measures the pause the user actually
    // took rather than time since the endpoint fired.
    private int _silenceSinceVoiceMs;

    // How long the current run of voiced chunks has lasted. Only a run as long as the minimum
    // speech length counts as the speaker talking again; a shorter one is a click or a burst of
    // noise (a Bluetooth headset makes them every second or two), the same thing the utterance
    // logic discards, and must not restart the pause.
    private int _voicedRunMs;
    private bool _hasUndeliveredText;
    private bool _autoSubmitRaised;
    private int _pendingTranscriptions;

    // Single-consumer transcription queue - audio is never dropped.
    private Channel<byte[]>? _transcriptionQueue;
    private Task? _transcriptionWorker;
    private CancellationTokenSource? _workerCts;

    // Capture gating state (ICaptureGating). Guarded by _captureLock except for
    // _captureSuspended, which the audio callback reads on every chunk.
    private volatile bool _captureSuspended;
    private int _bargeInRunMs;
    private bool _bargeInRaised;
    private int _bargeInPlaybackWarmupMs;
    private float _bargeInPlaybackPeakRms;
#endif

    public event EventHandler<string>? TextRecognized;
    public event EventHandler<string>? TextHypothesized;
    public event EventHandler? ListeningStateChanged;
    public event EventHandler<float>? AudioLevelChanged;
    public event EventHandler<string>? VoiceStatusChanged;
    public event EventHandler? SpeechEndedAfterSilence;
    public event EventHandler? BargeInDetected;

    public bool IsListening => _isListening;

#if WINDOWS
    public bool IsCaptureSuspended => _captureSuspended;
#else
    public bool IsCaptureSuspended => false;
#endif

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

    public WhisperHttpRecognitionService(WhisperOptions? options = null)
    {
        _options = options ?? new WhisperOptions();
        _serverUrl = (string.IsNullOrWhiteSpace(_options.ServerUrl)
            ? WhisperOptions.DefaultServerUrl
            : _options.ServerUrl).TrimEnd('/');

        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(120)
        };

        LoadDevices();

        AutomatonDebug.Log($"[WhisperHttp] Initialized - server: {_serverUrl}, sensitivity: {_options.VadSensitivity:F2}, " +
                           $"silenceTimeout: {_options.SilenceTimeoutMs}ms, minSpeech: {_options.MinSpeechMs}ms");
    }

    /// <summary>Convenience overload retained for callers that only override the URL.</summary>
    public WhisperHttpRecognitionService(string serverUrl)
        : this(new WhisperOptions { ServerUrl = serverUrl })
    {
    }

    private void LoadDevices()
    {
        AutomatonDebug.Log("[WhisperHttp] LoadDevices - entry");

        _availableDevices.Clear();
        _availableDevices.Add(new MicrophoneDevice { Id = "default", Name = "Default Microphone" });

#if WINDOWS
        // WASAPI endpoints, identified by their endpoint ID. The MME indices used before NAudio 3
        // shifted between sessions as devices came and went; an endpoint ID does not.
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    _availableDevices.Add(new MicrophoneDevice
                    {
                        Id = device.ID,
                        Name = device.FriendlyName
                    });
                    AutomatonDebug.Log($"[WhisperHttp] Device {device.FriendlyName} ({device.ID})");
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] Error loading devices: {ex.Message}");
        }
#endif

        AutomatonDebug.Log($"[WhisperHttp] LoadDevices - exit, {_availableDevices.Count} devices");
    }

#if WINDOWS
    /// <summary>
    /// The endpoint to record from. "default" is the system's default recording device (it used
    /// to be MME device 0, which is not necessarily the default). A saved number is an MME index
    /// from before NAudio 3; it cannot be mapped to an endpoint reliably, so it also means default
    /// until the user picks a device again. An endpoint that has gone falls back to default too.
    /// </summary>
    private MMDevice ResolveCaptureDevice(MMDeviceEnumerator enumerator)
    {
        var selected = _selectedDeviceId;
        if (!string.IsNullOrEmpty(selected) && selected != "default")
        {
            if (int.TryParse(selected, out _))
            {
                AutomatonDebug.LogWarning($"[WhisperHttp] Saved microphone '{selected}' is an old MME index; using the default device until one is chosen in Settings");
            }
            else
            {
                try
                {
                    var device = enumerator.GetDevice(selected);
                    if (device.State == DeviceState.Active)
                    {
                        return device;
                    }

                    AutomatonDebug.LogWarning($"[WhisperHttp] Saved microphone {device.FriendlyName} is {device.State}; using the default device");
                    device.Dispose();
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogWarning($"[WhisperHttp] Saved microphone '{selected}' is not available ({ex.Message}); using the default device");
                }
            }
        }

        return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
    }

    private void StartAudioCapture()
    {
        AutomatonDebug.Log("[WhisperHttp] StartAudioCapture - entry");

        ResetCaptureState();

        _workerCts = new CancellationTokenSource();

        var queue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });
        _transcriptionQueue = queue;

        // The channel is passed explicitly rather than read from the field, so a
        // stop/start cycle cannot leave the previous worker draining the new queue.
        var token = _workerCts.Token;
        _transcriptionWorker = Task.Run(() => TranscriptionWorkerAsync(queue, token));

        // Shared mode, asking the engine for 16 kHz mono PCM16 - what the VAD and whisper-server
        // take - rather than the device's own mix format.
        using var enumerator = new MMDeviceEnumerator();
        var device = ResolveCaptureDevice(enumerator);
        _captureDeviceName = device.FriendlyName;
        _pendingChunk.SetLength(0);
        _recorder = new WasapiRecorderBuilder()
            .WithDevice(device)
            .WithSharedMode()
            .WithFormat(new WaveFormat(SampleRate, 16, Channels))
            .WithBufferLength(ChunkMs * 2)
            .Build();

        _recorder.DataAvailable += OnDataAvailable;
        _recorder.RecordingStopped += OnRecordingStopped;
        _recorder.StartRecording();

        AutomatonDebug.Log($"[WhisperHttp] StartAudioCapture - exit, capturing on {DescribeSelectedDevice()} as {_recorder.WaveFormat}");
    }

    private void StopAudioCapture()
    {
        AutomatonDebug.Log("[WhisperHttp] StopAudioCapture - entry");

        if (_recorder != null)
        {
            try
            {
                _recorder.StopRecording();
                _recorder.DataAvailable -= OnDataAvailable;
                _recorder.RecordingStopped -= OnRecordingStopped;
                _recorder.Dispose();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[WhisperHttp] Error stopping capture: {ex.Message}");
            }
            finally
            {
                _recorder = null;
            }
        }

        // Flush any in-flight utterance before shutting the queue so the user does
        // not lose the words they were part-way through speaking.
        lock (_captureLock)
        {
            if (_inSpeech && _voicedMs >= _options.MinSpeechMs)
            {
                AutomatonDebug.Log($"[WhisperHttp] Flushing in-flight utterance on stop ({_voicedMs}ms voiced)");
                QueueUtteranceLocked();
            }
        }

        // Completing the writer lets the worker drain whatever is already queued and
        // exit on its own. Deliberately not waited on: Stop is called from the UI
        // thread when the user toggles the mic, and an in-flight transcription would
        // otherwise freeze the window for the duration of the request.
        _transcriptionQueue?.Writer.TryComplete();
        _transcriptionQueue = null;

        ResetCaptureState();

        AutomatonDebug.Log("[WhisperHttp] StopAudioCapture - exit");
    }

    private void ResetCaptureState()
    {
        lock (_captureLock)
        {
            _preRoll.Clear();
            _preRollBytes = 0;
            _utterance.Clear();
            _utteranceBytes = 0;
            _voicedMs = 0;
            _trailingSilenceMs = 0;
            _onsetRunMs = 0;
            _inSpeech = false;
            _calibrationSamples.Clear();
            _isCalibrated = false;
            _triggerThreshold = 0;
            _noiseFloor = 0;
            _idleDiagnosticAccumMs = 0;
            _listeningMs = 0;
            _maxRmsObserved = 0;
            _silenceWarningIssued = false;
            _silenceSinceVoiceMs = 0;
            _voicedRunMs = 0;
            _hasUndeliveredText = false;
            _autoSubmitRaised = false;
            _bargeInRunMs = 0;
            _bargeInRaised = false;
            _bargeInPlaybackWarmupMs = 0;
            _bargeInPlaybackPeakRms = 0;
            Volatile.Write(ref _pendingTranscriptions, 0);
        }

        // Deliberately outside the state reset above: a stop/start cycle must come
        // back with a live microphone even if something suspended it and never
        // resumed. Suspension is re-applied by whoever wants it.
        _captureSuspended = false;
    }

    /// <summary>
    /// Clears the speech-detection accumulators without touching the noise-floor
    /// calibration or the auto-submit bookkeeping. Used on resume so that audio from
    /// before a suspension is not stitched onto audio from after it.
    /// Caller must hold <see cref="_captureLock"/>.
    /// </summary>
    private void ResetSpeechDetectionLocked()
    {
        _preRoll.Clear();
        _preRollBytes = 0;
        _utterance.Clear();
        _utteranceBytes = 0;
        _voicedMs = 0;
        _trailingSilenceMs = 0;
        _onsetRunMs = 0;
        _inSpeech = false;
        _bargeInRunMs = 0;
        _bargeInRaised = false;
        _bargeInPlaybackWarmupMs = 0;
        _bargeInPlaybackPeakRms = 0;
    }

    /// <summary>
    /// Learns the level at which playback leaks into the microphone, then accumulates
    /// consecutive chunks that are louder still. Returns true once per suspension.
    /// Caller must hold <see cref="_captureLock"/>.
    /// </summary>
    private bool TrackBargeInLocked(float rms, int chunkMs)
    {
        if (!_isCalibrated || _bargeInRaised)
        {
            return false;
        }

        float ordinaryBargeInThreshold = _triggerThreshold * BargeInThresholdMultiplier;

        // Do not begin the warm-up while TTS is still being generated and the room is
        // quiet. Starting on the first playback-like chunk makes this independent of
        // provider/network latency between SuspendCapture and audible speech.
        if (_bargeInPlaybackWarmupMs == 0 && rms <= ordinaryBargeInThreshold)
        {
            return false;
        }

        if (_bargeInPlaybackWarmupMs < BargeInPlaybackWarmupMs)
        {
            _bargeInPlaybackPeakRms = Math.Max(_bargeInPlaybackPeakRms, rms);
            _bargeInPlaybackWarmupMs += chunkMs;
            _bargeInRunMs = 0;
            return false;
        }

        float playbackAwareThreshold = Math.Max(
            ordinaryBargeInThreshold,
            _bargeInPlaybackPeakRms * BargeInPlaybackMultiplier);

        if (rms <= playbackAwareThreshold)
        {
            _bargeInRunMs = 0;
            return false;
        }

        _bargeInRunMs += chunkMs;

        if (_bargeInRunMs < BargeInSustainMs)
        {
            return false;
        }

        _bargeInRaised = true;
        return true;
    }

    /// <summary>
    /// A WASAPI packet: only valid during the call, so it is copied into the pending chunk, and
    /// every full <see cref="ChunkMs"/> of audio is processed as one chunk, as WaveIn used to deliver.
    /// </summary>
    private void OnDataAvailable(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        _pendingChunk.Write(buffer);
        var chunkBytes = MsToBytes(ChunkMs);
        while (_pendingChunk.Length >= chunkBytes)
        {
            var pending = _pendingChunk.GetBuffer();
            var chunk = new byte[chunkBytes];
            Buffer.BlockCopy(pending, 0, chunk, 0, chunkBytes);
            var rest = (int)_pendingChunk.Length - chunkBytes;
            Buffer.BlockCopy(pending, chunkBytes, pending, 0, rest);
            _pendingChunk.SetLength(rest);
            ProcessChunk(chunk);
        }
    }

    private void ProcessChunk(byte[] chunk)
    {
        float rms = CalculateRms(chunk, chunk.Length);
        float peak = CalculatePeak(chunk, chunk.Length);
        AudioLevelChanged?.Invoke(this, peak);

        int chunkMs = BytesToMs(chunk.Length);
        bool raiseAutoSubmit = false;

        // Suspended: the audio is discarded rather than recognised, but the level is
        // still watched so the user can talk over whatever the app is saying.
        if (_captureSuspended)
        {
            bool raiseBargeIn;
            lock (_captureLock)
            {
                raiseBargeIn = TrackBargeInLocked(rms, chunkMs);
            }

            if (raiseBargeIn)
            {
                AutomatonDebug.Log($"[WhisperHttp] Barge-in detected while suspended (rms {rms:F0} over {BargeInSustainMs}ms)");
                BargeInDetected?.Invoke(this, EventArgs.Empty);
            }

            return;
        }

        lock (_captureLock)
        {
            CheckForSilentDeviceLocked(rms, chunkMs);

            if (!_isCalibrated)
            {
                CalibrateLocked(rms, chunkMs);
                PushPreRollLocked(chunk);
                return;
            }

            bool isVoiced = rms > _triggerThreshold;

            raiseAutoSubmit = TrackSilenceForAutoSubmitLocked(chunkMs, isVoiced);

            if (!_inSpeech)
            {
                HandleIdleChunkLocked(chunk, chunkMs, rms, isVoiced);
            }
            else
            {
                HandleSpeechChunkLocked(chunk, chunkMs, isVoiced);
            }
        }

        // Raised outside the lock: handlers marshal to the UI thread and go on to
        // send a message, which must not run while the audio callback holds the lock.
        if (raiseAutoSubmit)
        {
            AutomatonDebug.Log("[WhisperHttp] Speech ended after silence - requesting auto-submit");
            SpeechEndedAfterSilence?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Decides whether the speaker has finished. Requires three things together:
    /// a long enough pause since the last voiced audio, at least one transcription
    /// already delivered, and nothing still queued or in flight - otherwise the
    /// submit would fire before the words it is meant to send have arrived.
    /// Returns true exactly once per utterance group.
    /// </summary>
    private bool TrackSilenceForAutoSubmitLocked(int chunkMs, bool isVoiced)
    {
        if (isVoiced)
        {
            _voicedRunMs += chunkMs;
            if (_voicedRunMs < _options.MinSpeechMs)
            {
                // Too short to be speech yet: the pause is neither restarted nor extended.
                return false;
            }

            if (_silenceSinceVoiceMs > 0)
            {
                AutomatonDebug.Log($"[WhisperHttp] Auto-submit: speech resumed after {_silenceSinceVoiceMs}ms of pause");
            }

            _silenceSinceVoiceMs = 0;
            _autoSubmitRaised = false;
            return false;
        }

        _voicedRunMs = 0;
        _silenceSinceVoiceMs += chunkMs;

        if (!_options.AutoSubmitOnSilence)
        {
            return false;
        }

        if (_autoSubmitRaised || !_hasUndeliveredText)
        {
            return false;
        }

        if (_silenceSinceVoiceMs < _options.AutoSubmitSilenceMs)
        {
            return false;
        }

        if (Volatile.Read(ref _pendingTranscriptions) > 0)
        {
            return false;
        }

        _autoSubmitRaised = true;
        _hasUndeliveredText = false;
        return true;
    }

    /// <summary>
    /// Measures the ambient noise floor over the first CalibrationMs of capture and
    /// derives a trigger threshold from it, so the same settings work on a quiet
    /// headset and in a noisy room.
    /// </summary>
    private void CalibrateLocked(float rms, int chunkMs)
    {
        _calibrationSamples.Add(rms);

        int elapsedMs = _calibrationSamples.Count * Math.Max(chunkMs, 1);
        if (elapsedMs < CalibrationMs)
        {
            return;
        }

        // 25th percentile rather than the median: if the user clicks the mic and
        // starts talking immediately, or the click itself is picked up, over half
        // the window can be speech. A low percentile still lands on the quiet part.
        var sorted = _calibrationSamples.OrderBy(v => v).ToList();
        float percentile25 = sorted[sorted.Count / 4];

        _noiseFloor = Math.Max(percentile25, 10f);
        _triggerThreshold = ComputeThreshold(_noiseFloor);
        _isCalibrated = true;

        AutomatonDebug.Log($"[WhisperHttp] Calibrated over {elapsedMs}ms - noiseFloor: {_noiseFloor:F1}, " +
                           $"triggerThreshold: {_triggerThreshold:F1}");
        VoiceStatusChanged?.Invoke(this, "Listening...");
    }

    /// <summary>
    /// Derives the speech trigger threshold from the sensitivity setting and the
    /// measured noise floor.
    ///
    /// The sensitivity term is an absolute level and is what normally decides the
    /// threshold - at the default 0.5 it produces 200, the value this pipeline is
    /// known to work at. The noise floor only ever raises it, for genuinely noisy
    /// rooms, and the result is hard-capped so it can never exceed what speech can
    /// reach.
    /// </summary>
    private float ComputeThreshold(float noiseFloor)
    {
        double sensitivity = Math.Clamp(_options.VadSensitivity, 0.0, 1.0);

        // sensitivity 1.0 -> 60 (most sensitive), 0.5 -> 200, 0.0 -> 340.
        double sensitivityFloor = 340.0 - (sensitivity * 280.0);

        // Only 2.5x the noise floor, so a moderately noisy room nudges the
        // threshold up rather than dominating it.
        double noiseDerived = noiseFloor * 2.5;

        double threshold = Math.Max(sensitivityFloor, noiseDerived);
        return (float)Math.Clamp(threshold, MinTriggerThreshold, MaxTriggerThreshold);
    }

    /// <summary>
    /// Tracks the noise floor while idle so a bad initial calibration corrects
    /// itself instead of wedging capture permanently. Only quiet chunks feed the
    /// estimate, and it moves slowly.
    /// </summary>
    private void UpdateNoiseFloorLocked(float rms)
    {
        if (rms > _triggerThreshold)
        {
            return;
        }

        _noiseFloor = (_noiseFloor * 0.95f) + (rms * 0.05f);
        _triggerThreshold = ComputeThreshold(_noiseFloor);
    }

    /// <summary>
    /// Detects a capture device that is open and delivering chunks but whose audio
    /// is flat silence, and reports it once. Windows will happily hand out a
    /// muted or powered-off device as the system default, and every downstream
    /// symptom of that looks identical to "the user said nothing".
    /// </summary>
    private void CheckForSilentDeviceLocked(float rms, int chunkMs)
    {
        if (_silenceWarningIssued)
        {
            return;
        }

        if (rms > _maxRmsObserved)
        {
            _maxRmsObserved = rms;
        }

        _listeningMs += chunkMs;
        if (_listeningMs < SilenceWatchdogMs)
        {
            return;
        }

        _silenceWarningIssued = true;

        if (_maxRmsObserved >= SilenceWatchdogRms)
        {
            AutomatonDebug.Log($"[WhisperHttp] Device check passed - peak RMS {_maxRmsObserved:F1} over " +
                               $"{_listeningMs}ms");
            return;
        }

        AutomatonDebug.LogError($"[WhisperHttp] Microphone appears SILENT - peak RMS {_maxRmsObserved:F1} over " +
                                $"{_listeningMs}ms on device '{DescribeSelectedDevice()}'. The device is open but " +
                                "producing no audio (muted, powered off, or the wrong endpoint). " +
                                "Choose a different Microphone Device in Settings.");
        VoiceStatusChanged?.Invoke(this, "Microphone is silent - check device in Settings");
    }

    private string DescribeSelectedDevice() =>
        string.IsNullOrEmpty(_captureDeviceName)
            ? $"'{_selectedDeviceId ?? "default"}'"
            : $"{_captureDeviceName} (selected '{_selectedDeviceId ?? "default"}')";

    /// <summary>The endpoint the current capture opened, for logs and the silent-device warning.</summary>
    private string? _captureDeviceName;

    private void LogIdleDiagnosticLocked(float rms, int chunkMs)
    {
        _idleDiagnosticAccumMs += chunkMs;
        if (_idleDiagnosticAccumMs < IdleDiagnosticIntervalMs)
        {
            return;
        }

        _idleDiagnosticAccumMs = 0;
        AutomatonDebug.Log($"[WhisperHttp] Idle - rms: {rms:F1}, noiseFloor: {_noiseFloor:F1}, " +
                           $"threshold: {_triggerThreshold:F1} (speak to compare)");
    }

    private void HandleIdleChunkLocked(byte[] chunk, int chunkMs, float rms, bool isVoiced)
    {
        PushPreRollLocked(chunk);
        LogIdleDiagnosticLocked(rms, chunkMs);

        if (!isVoiced)
        {
            UpdateNoiseFloorLocked(rms);
            _onsetRunMs = 0;
            return;
        }

        _onsetRunMs += chunkMs;
        if (_onsetRunMs < OnsetMs)
        {
            return;
        }

        // Speech onset confirmed - seed the utterance with the pre-roll so the
        // leading syllable (already spoken before the threshold was crossed) survives.
        _inSpeech = true;
        _trailingSilenceMs = 0;
        _voicedMs = _onsetRunMs;
        _onsetRunMs = 0;

        _utterance.Clear();
        _utteranceBytes = 0;

        foreach (var preRollChunk in _preRoll)
        {
            _utterance.Add(preRollChunk);
            _utteranceBytes += preRollChunk.Length;
        }

        _preRoll.Clear();
        _preRollBytes = 0;

        AutomatonDebug.Log($"[WhisperHttp] Speech onset - seeded with {BytesToMs(_utteranceBytes)}ms of pre-roll " +
                           $"(threshold was {_triggerThreshold:F1})");
        VoiceStatusChanged?.Invoke(this, "Voice detected...");
    }

    private void HandleSpeechChunkLocked(byte[] chunk, int chunkMs, bool isVoiced)
    {
        // Every chunk is kept while in speech, voiced or not. The silences between
        // words are part of the signal Whisper needs.
        _utterance.Add(chunk);
        _utteranceBytes += chunk.Length;

        if (isVoiced)
        {
            _voicedMs += chunkMs;
            _trailingSilenceMs = 0;
        }
        else
        {
            _trailingSilenceMs += chunkMs;
        }

        if (_trailingSilenceMs >= _options.SilenceTimeoutMs)
        {
            AutomatonDebug.Log($"[WhisperHttp] Endpoint - {_trailingSilenceMs}ms trailing silence, " +
                               $"{_voicedMs}ms voiced, {BytesToMs(_utteranceBytes)}ms total");
            EndUtteranceLocked();
            return;
        }

        if (BytesToMs(_utteranceBytes) >= _options.MaxUtteranceMs)
        {
            AutomatonDebug.LogWarning($"[WhisperHttp] Max utterance length reached ({_options.MaxUtteranceMs}ms) - flushing");
            EndUtteranceLocked();
        }
    }

    private void EndUtteranceLocked()
    {
        bool longEnough = _voicedMs >= _options.MinSpeechMs;

        if (!longEnough)
        {
            AutomatonDebug.Log($"[WhisperHttp] Discarding utterance - only {_voicedMs}ms voiced, " +
                               $"minimum is {_options.MinSpeechMs}ms");
        }
        else
        {
            QueueUtteranceLocked();
        }

        _utterance.Clear();
        _utteranceBytes = 0;
        _voicedMs = 0;
        _trailingSilenceMs = 0;
        _onsetRunMs = 0;
        _inSpeech = false;

        if (longEnough)
        {
            return;
        }

        VoiceStatusChanged?.Invoke(this, "Listening...");
    }

    /// <summary>
    /// Hands the accumulated utterance to the transcription queue. Must be called
    /// with _captureLock held.
    /// </summary>
    private void QueueUtteranceLocked()
    {
        if (_utteranceBytes <= 0)
        {
            return;
        }

        byte[] combined = new byte[_utteranceBytes];
        int offset = 0;
        foreach (var chunk in _utterance)
        {
            Buffer.BlockCopy(chunk, 0, combined, offset, chunk.Length);
            offset += chunk.Length;
        }

        var queue = _transcriptionQueue;
        if (queue == null)
        {
            AutomatonDebug.LogWarning("[WhisperHttp] Transcription queue unavailable - utterance dropped");
            return;
        }

        // Counted before the write so the auto-submit check can never observe an
        // empty queue while an utterance is on its way into it.
        Interlocked.Increment(ref _pendingTranscriptions);

        if (!queue.Writer.TryWrite(combined))
        {
            Interlocked.Decrement(ref _pendingTranscriptions);
            AutomatonDebug.LogError("[WhisperHttp] Failed to enqueue utterance for transcription");
            return;
        }

        AutomatonDebug.Log($"[WhisperHttp] Queued {BytesToMs(combined.Length)}ms of audio for transcription");
        VoiceStatusChanged?.Invoke(this, "Sending to processor...");
    }

    /// <summary>
    /// Single consumer that drains the transcription queue in order. Because it is
    /// the only consumer, transcriptions never overlap and audio is never dropped
    /// because a previous request was still running.
    /// </summary>
    private async Task TranscriptionWorkerAsync(Channel<byte[]> queue, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("[WhisperHttp] TranscriptionWorker - started");

        if (queue == null)
        {
            AutomatonDebug.LogError("[WhisperHttp] TranscriptionWorker - queue was null, exiting");
            return;
        }

        try
        {
            await foreach (var pcm in queue.Reader.ReadAllAsync(cancellationToken))
            {
                if (pcm == null || pcm.Length == 0)
                {
                    continue;
                }

                try
                {
                    await ProcessUtteranceAsync(pcm);
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[WhisperHttp] Error processing utterance: {ex.Message}");
                }
                finally
                {
                    // Decremented even on failure, otherwise one bad request would
                    // block auto-submit for the rest of the session.
                    Interlocked.Decrement(ref _pendingTranscriptions);
                }
            }
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.LogWarning("[WhisperHttp] TranscriptionWorker - cancelled");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] TranscriptionWorker - fatal: {ex.Message}");
        }

        AutomatonDebug.Log("[WhisperHttp] TranscriptionWorker - exited");
    }

    private async Task ProcessUtteranceAsync(byte[] pcm)
    {
        if (pcm == null || pcm.Length == 0)
        {
            return;
        }

        AutomatonDebug.Log($"[WhisperHttp] ProcessUtterance - entry, {BytesToMs(pcm.Length)}ms");

        byte[] prepared = _options.NormaliseAudio ? Normalise(pcm) : pcm;
        prepared = PadToMinimumDuration(prepared, PadToMs);

        byte[] wav = CreateWavFromPcm(prepared);
        string? text = await SendToWhisperAsync(wav);

        if (string.IsNullOrWhiteSpace(text))
        {
            AutomatonDebug.Log("[WhisperHttp] ProcessUtterance - exit, no text returned");
            VoiceStatusChanged?.Invoke(this, "Listening...");
            return;
        }

        string cleanText = FilterSoundAnnotations(text.Trim());
        if (string.IsNullOrWhiteSpace(cleanText))
        {
            AutomatonDebug.Log($"[WhisperHttp] ProcessUtterance - exit, discarded as annotation-only: '{text.Trim()}'");
            VoiceStatusChanged?.Invoke(this, "Listening...");
            return;
        }

        AutomatonDebug.Log($"[WhisperHttp] Recognized: '{cleanText}'");

        lock (_captureLock)
        {
            _hasUndeliveredText = true;
            _autoSubmitRaised = false;
        }

        TextRecognized?.Invoke(this, cleanText);
        VoiceStatusChanged?.Invoke(this, "Listening...");

        AutomatonDebug.Log("[WhisperHttp] ProcessUtterance - exit");
    }

    private void PushPreRollLocked(byte[] chunk)
    {
        _preRoll.Enqueue(chunk);
        _preRollBytes += chunk.Length;

        int maxBytes = MsToBytes(PreRollMs);
        while (_preRollBytes > maxBytes && _preRoll.Count > 0)
        {
            var evicted = _preRoll.Dequeue();
            _preRollBytes -= evicted.Length;
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e?.Exception != null)
        {
            AutomatonDebug.LogError($"[WhisperHttp] Recording stopped with error: {e.Exception.Message}");
        }
    }
#endif

    private static int BytesToMs(int bytes)
    {
        return (int)((long)bytes * 1000 / (SampleRate * Channels * BytesPerSample));
    }

    private static int MsToBytes(int ms)
    {
        return ms * SampleRate * Channels * BytesPerSample / 1000;
    }

    private static float CalculateRms(byte[] buffer, int byteCount)
    {
        if (buffer == null || byteCount <= 1)
        {
            return 0f;
        }

        double sum = 0;
        int sampleCount = byteCount / 2;
        for (int i = 0; i + 1 < byteCount; i += 2)
        {
            short sample = (short)(buffer[i] | (buffer[i + 1] << 8));
            sum += (double)sample * sample;
        }

        return (float)Math.Sqrt(sum / sampleCount);
    }

    private static float CalculatePeak(byte[] buffer, int byteCount)
    {
        if (buffer == null || byteCount <= 1)
        {
            return 0f;
        }

        float max = 0f;
        for (int i = 0; i + 1 < byteCount; i += 2)
        {
            short sample = (short)(buffer[i] | (buffer[i + 1] << 8));
            float magnitude = Math.Abs(sample / 32768f);
            if (magnitude > max)
            {
                max = magnitude;
            }
        }

        return max;
    }

    /// <summary>
    /// Scales the utterance so its peak sits near -3 dBFS. Whisper is noticeably
    /// worse on quiet input. Gain is capped so a near-silent capture is not
    /// amplified into pure noise.
    /// </summary>
    private static byte[] Normalise(byte[] pcm)
    {
        if (pcm == null || pcm.Length < 2)
        {
            return pcm ?? Array.Empty<byte>();
        }

        short peak = 0;
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            short sample = (short)(pcm[i] | (pcm[i + 1] << 8));
            int magnitude = Math.Abs((int)sample);
            if (magnitude > peak)
            {
                peak = (short)Math.Min(magnitude, short.MaxValue);
            }
        }

        if (peak <= 0)
        {
            return pcm;
        }

        const float targetPeak = 23197f; // ~ -3 dBFS
        float gain = targetPeak / peak;

        if (gain <= 1.05f)
        {
            return pcm;
        }

        gain = Math.Min(gain, 8f);

        byte[] result = new byte[pcm.Length];
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            short sample = (short)(pcm[i] | (pcm[i + 1] << 8));
            int scaled = (int)(sample * gain);
            scaled = Math.Clamp(scaled, short.MinValue, short.MaxValue);
            result[i] = (byte)(scaled & 0xFF);
            result[i + 1] = (byte)((scaled >> 8) & 0xFF);
        }

        AutomatonDebug.Log($"[WhisperHttp] Normalised audio - peak {peak} -> gain {gain:F2}x");
        return result;
    }

    /// <summary>
    /// Pads short utterances with trailing silence. Whisper operates on 30s windows
    /// and produces hallucinated filler ("Thank you.", "Bye.") on very short input.
    /// </summary>
    private static byte[] PadToMinimumDuration(byte[] pcm, int minimumMs)
    {
        if (pcm == null)
        {
            return Array.Empty<byte>();
        }

        int minimumBytes = MsToBytes(minimumMs);
        if (pcm.Length >= minimumBytes)
        {
            return pcm;
        }

        byte[] padded = new byte[minimumBytes];
        Buffer.BlockCopy(pcm, 0, padded, 0, pcm.Length);
        return padded;
    }

    public void Start()
    {
        AutomatonDebug.Log("[WhisperHttp] Start - entry");

        if (_isListening)
        {
            AutomatonDebug.Log("[WhisperHttp] Start - exit, already listening");
            return;
        }

        try
        {
            // Status is set before capture starts: calibration completes within a
            // second and emits "Listening...", which a later "Calibrating..." would
            // overwrite and leave stuck.
            VoiceStatusChanged?.Invoke(this, "Calibrating...");

#if WINDOWS
            StartAudioCapture();
#endif
            _isListening = true;
            ListeningStateChanged?.Invoke(this, EventArgs.Empty);

            // Confirm the server is actually there. Without this an unreachable or
            // wrong-port server is indistinguishable from "nothing was said" - the
            // status just sits on Listening and no text ever appears.
            _ = Task.Run(VerifyServerReachableAsync);

            AutomatonDebug.Log("[WhisperHttp] Start - exit, listening");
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
        AutomatonDebug.Log("[WhisperHttp] Stop - entry");

        if (!_isListening)
        {
            AutomatonDebug.Log("[WhisperHttp] Stop - exit, not listening");
            return;
        }

        try
        {
            _isListening = false;

#if WINDOWS
            StopAudioCapture();
#endif
            AudioLevelChanged?.Invoke(this, 0f);
            VoiceStatusChanged?.Invoke(this, "");
            ListeningStateChanged?.Invoke(this, EventArgs.Empty);
            AutomatonDebug.Log("[WhisperHttp] Stop - exit");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] Error stopping: {ex.Message}");
        }
    }

    public void Toggle()
    {
        if (_isListening)
        {
            Stop();
            return;
        }

        Start();
    }

    public void SuspendCapture(string reason)
    {
        AutomatonDebug.Log($"[WhisperHttp] SuspendCapture - entry, reason={reason ?? "(none)"}");

#if WINDOWS
        if (_captureSuspended)
        {
            AutomatonDebug.Log("[WhisperHttp] SuspendCapture - exit, already suspended");
            return;
        }

        _captureSuspended = true;

        // Anything the user was part-way through saying is sent for transcription
        // rather than thrown away - suspension is about ignoring what comes next,
        // not about discarding words already spoken.
        lock (_captureLock)
        {
            if (_inSpeech && _voicedMs >= _options.MinSpeechMs)
            {
                AutomatonDebug.Log($"[WhisperHttp] SuspendCapture - flushing in-flight utterance ({_voicedMs}ms voiced)");
                QueueUtteranceLocked();
            }

            ResetSpeechDetectionLocked();
        }

        AutomatonDebug.Log("[WhisperHttp] SuspendCapture - exit, suspended");
#else
        AutomatonDebug.Log("[WhisperHttp] SuspendCapture - exit, no capture on this platform");
#endif
    }

    public void ResumeCapture(string reason)
    {
        AutomatonDebug.Log($"[WhisperHttp] ResumeCapture - entry, reason={reason ?? "(none)"}");

#if WINDOWS
        if (!_captureSuspended)
        {
            AutomatonDebug.Log("[WhisperHttp] ResumeCapture - exit, not suspended");
            return;
        }

        lock (_captureLock)
        {
            ResetSpeechDetectionLocked();
        }

        _captureSuspended = false;

        AutomatonDebug.Log("[WhisperHttp] ResumeCapture - exit, capturing");
#else
        AutomatonDebug.Log("[WhisperHttp] ResumeCapture - exit, no capture on this platform");
#endif
    }

    private byte[] CreateWavFromPcm(byte[] pcmData)
    {
        if (pcmData == null)
        {
            pcmData = Array.Empty<byte>();
        }

        using var ms = new MemoryStream();

        int byteRate = SampleRate * Channels * BytesPerSample;
        int blockAlign = Channels * BytesPerSample;

        ms.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        ms.Write(BitConverter.GetBytes(36 + pcmData.Length));
        ms.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));

        ms.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        ms.Write(BitConverter.GetBytes(16));
        ms.Write(BitConverter.GetBytes((short)1));
        ms.Write(BitConverter.GetBytes((short)Channels));
        ms.Write(BitConverter.GetBytes(SampleRate));
        ms.Write(BitConverter.GetBytes(byteRate));
        ms.Write(BitConverter.GetBytes((short)blockAlign));
        ms.Write(BitConverter.GetBytes((short)16));

        ms.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        ms.Write(BitConverter.GetBytes(pcmData.Length));
        ms.Write(pcmData);

        return ms.ToArray();
    }

    /// <summary>
    /// Removes sound annotations such as [BLANK_AUDIO] or (wind blowing).
    /// The server's -sns flag suppresses most of these at the decoder; this is a
    /// backstop for the rest.
    /// </summary>
    private static string FilterSoundAnnotations(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        var result = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"\[([^\]]+)\]",
            " ",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        result = System.Text.RegularExpressions.Regex.Replace(
            result,
            @"\(([^\)]+)\)",
            " ",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        result = System.Text.RegularExpressions.Regex.Replace(result, @"\s+", " ").Trim();

        return result;
    }

    private void AddInferenceFields(MultipartFormDataContent content)
    {
        if (content == null)
        {
            return;
        }

        content.Add(new StringContent("0.0"), "temperature");
        content.Add(new StringContent("json"), "response_format");

        if (!string.IsNullOrWhiteSpace(_options.Language))
        {
            content.Add(new StringContent(_options.Language), "language");
        }

        if (!string.IsNullOrWhiteSpace(_options.Prompt))
        {
            content.Add(new StringContent(_options.Prompt), "prompt");
        }
    }

    private async Task<string?> SendToWhisperAsync(byte[] wavData)
    {
        if (wavData == null || wavData.Length == 0)
        {
            AutomatonDebug.LogWarning("[WhisperHttp] SendToWhisper - no data");
            return null;
        }

        AutomatonDebug.Log($"[WhisperHttp] SendToWhisper - entry, posting {wavData.Length} bytes to {_serverUrl}/inference");

        try
        {
            using var content = new MultipartFormDataContent();
            using var fileContent = new ByteArrayContent(wavData);
            fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
            content.Add(fileContent, "file", "audio.wav");
            AddInferenceFields(content);

            var response = await _httpClient.PostAsync($"{_serverUrl}/inference", content);
            var rawResponse = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                AutomatonDebug.LogError($"[WhisperHttp] SendToWhisper - failed {response.StatusCode}: {rawResponse}");
                return null;
            }

            var options = new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            };
            var result = System.Text.Json.JsonSerializer.Deserialize<WhisperResponse>(rawResponse, options);

            if (result == null || string.IsNullOrWhiteSpace(result.Text))
            {
                AutomatonDebug.Log($"[WhisperHttp] SendToWhisper - exit, empty result. Raw: {rawResponse}");
                return null;
            }

            AutomatonDebug.Log($"[WhisperHttp] SendToWhisper - exit, got {result.Text.Trim().Length} chars");
            return result.Text.Trim();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] SendToWhisper - error: {ex.Message}");
            return null;
        }
    }

    public async Task<string?> TranscribeFileAsync(string wavFilePath)
    {
        if (string.IsNullOrWhiteSpace(wavFilePath))
        {
            AutomatonDebug.LogWarning("[WhisperHttp] TranscribeFile - no path supplied");
            return null;
        }

        AutomatonDebug.Log($"[WhisperHttp] TranscribeFile - entry: {wavFilePath}");

        if (!File.Exists(wavFilePath))
        {
            AutomatonDebug.LogError($"[WhisperHttp] TranscribeFile - file not found: {wavFilePath}");
            return null;
        }

        try
        {
            byte[] wavData = await File.ReadAllBytesAsync(wavFilePath);
            var text = await TranscribeWavAsync(wavData, Path.GetFileName(wavFilePath));

            AutomatonDebug.Log("[WhisperHttp] TranscribeFile - exit");
            return text;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] TranscribeFile - error: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Transcribes a WAV that is already in memory.
    ///
    /// The path a remote client's dictation takes: no capture device is involved, so
    /// this never touches the microphone arbiter, the VAD, or the state of the live
    /// recogniser. It can safely run while someone at this machine is dictating.
    /// </summary>
    public async Task<string?> TranscribeWavAsync(byte[] wavData, string fileName = "audio.wav")
    {
        AutomatonDebug.Log($"[WhisperHttp] TranscribeWav - entry: bytes={wavData?.Length ?? -1}");

        if (wavData == null || wavData.Length == 0)
        {
            AutomatonDebug.LogWarning("[WhisperHttp] TranscribeWav - exit, no audio supplied");
            return null;
        }

        try
        {
            using var content = new MultipartFormDataContent();
            using var fileContent = new ByteArrayContent(wavData);
            fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
            content.Add(fileContent, "file", string.IsNullOrWhiteSpace(fileName) ? "audio.wav" : fileName);
            AddInferenceFields(content);

            var response = await _httpClient.PostAsync($"{_serverUrl}/inference", content);
            var rawResponse = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                AutomatonDebug.LogError($"[WhisperHttp] TranscribeWav - failed {response.StatusCode}: {rawResponse}");
                return null;
            }

            var options = new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            };
            var result = System.Text.Json.JsonSerializer.Deserialize<WhisperResponse>(rawResponse, options);

            AutomatonDebug.Log($"[WhisperHttp] TranscribeWav - exit, chars={result?.Text?.Trim().Length ?? 0}");
            return result?.Text?.Trim();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] TranscribeWav - error: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Pings the server once at startup and reports the outcome through the status
    /// channel, so a misconfigured URL or a server that was never started shows up
    /// immediately instead of looking like silence.
    /// </summary>
    private async Task VerifyServerReachableAsync()
    {
        AutomatonDebug.Log($"[WhisperHttp] VerifyServerReachable - entry, {_serverUrl}");

        var result = await PingAsync();

        if (!_isListening)
        {
            AutomatonDebug.Log("[WhisperHttp] VerifyServerReachable - exit, no longer listening");
            return;
        }

        if (result == null)
        {
            AutomatonDebug.LogError($"[WhisperHttp] Whisper server not reachable at {_serverUrl} - " +
                                    "start whisper-server, or correct the URL in Settings");
            VoiceStatusChanged?.Invoke(this, $"Whisper server unreachable ({_serverUrl})");
            return;
        }

        AutomatonDebug.Log("[WhisperHttp] VerifyServerReachable - exit, server responding");
    }

    /// <summary>
    /// Verifies the server is reachable and responding. Returns null on failure.
    /// </summary>
    /// <summary>
    /// Whether whisper-server is reachable. See <see cref="IAudioTranscriber"/>.
    /// </summary>
    public async Task<bool> IsAvailableAsync()
    {
        var result = await PingAsync();
        AutomatonDebug.Log($"[WhisperHttp] IsAvailable - {(result != null ? "reachable" : "unreachable")}");
        return result != null;
    }

    public async Task<string?> PingAsync()
    {
        AutomatonDebug.Log("[WhisperHttp] Ping - entry");

        try
        {
            // A plain GET, not a silent inference. Posting a second of silence to
            // /inference on every mic start burns a GPU decode and - with server
            // side VAD enabled - emits an alarming "0 speech segments" banner in
            // the whisper console that looks like a transcription failure.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var response = await _httpClient.GetAsync(_serverUrl, cts.Token);

            AutomatonDebug.Log($"[WhisperHttp] Ping - exit, status {response.StatusCode}");
            return response.IsSuccessStatusCode ? response.StatusCode.ToString() : null;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WhisperHttp] Ping - error: {ex.Message}");
            return null;
        }
    }

    private class WhisperResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("text")]
        public string? Text { get; set; }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        AutomatonDebug.Log("[WhisperHttp] Dispose - entry");

        Stop();

#if WINDOWS
        // Give a draining transcription a brief chance to finish before the
        // HttpClient it is using is torn out from under it.
        try
        {
            _transcriptionWorker?.Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[WhisperHttp] Transcription worker did not finish cleanly: {ex.Message}");
        }

        _workerCts?.Cancel();
        _workerCts?.Dispose();
        _workerCts = null;
        _transcriptionWorker = null;
#endif

        _httpClient.Dispose();

        AutomatonDebug.Log("[WhisperHttp] Dispose - exit");
        GC.SuppressFinalize(this);
    }
}
