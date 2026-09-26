using System.Diagnostics;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Automaton.UI.Services.LiveVoice;

/// <summary>
/// Live voice's audio (LIVEVOICE.md §2.1): the mic and the speakers open together for the whole
/// session, with echo cancellation between them.
///
/// Capture delivers 10 ms frames of 16 kHz mono floats through <see cref="FrameCaptured"/>, after
/// the echo is removed and after the warm-up (Windows' processing swallows the first second or
/// so of a new stream). Playback is our own continuous stream at 48 kHz mono: silence when there
/// is nothing to say, so the WebRTC reference never has gaps, and <see cref="FlushPlayback"/> can
/// silence Automaton mid-word for barge-in.
/// </summary>
public sealed class DuplexAudio : ILiveVoiceAudio
{
    public const int CaptureRate = 16000;
    public const int PlaybackRate = 48000;

    int ILiveVoiceAudio.PlaybackRate => PlaybackRate;

    private EchoCancellationMode _mode;
    private readonly int _warmUpMs;
    private readonly FrameAccumulator _captureFrames = new(CaptureRate / 100);
    private readonly Stopwatch _sinceStart = new();

    private MMDeviceEnumerator? _enumerator;
    private WasapiRecorder? _recorder;
    private WasapiPlayer? _player;
    private PlaybackQueue? _queue;
    private WebRtcAudioProcessor? _webRtc;
    private bool _disposed;

    private readonly string? _microphoneId;
    private readonly string? _speakersId;
    private readonly bool _fallBackFromWindowsAec;

    /// <param name="microphoneId">The capture endpoint to use; null or empty for the Windows default.</param>
    /// <param name="speakersId">The render endpoint to use; null or empty for the Windows default.</param>
    /// <param name="fallBackFromWindowsAec">
    /// When the microphone cannot take Windows' echo cancellation (a Bluetooth headset, most USB
    /// mics), start with WebRTC's instead of failing. The Echo check turns this off, since it is
    /// measuring each mode as asked.
    /// </param>
    public DuplexAudio(EchoCancellationMode mode, int warmUpMs, string? microphoneId = null, string? speakersId = null, bool fallBackFromWindowsAec = true)
    {
        _mode = mode;
        _warmUpMs = Math.Max(0, warmUpMs);
        _microphoneId = microphoneId;
        _speakersId = speakersId;
        _fallBackFromWindowsAec = fallBackFromWindowsAec;
    }

    /// <summary>A 10 ms frame (160 samples) of the mic at 16 kHz, echo removed. Only valid during the call.</summary>
    public event Action<float[]>? FrameCaptured;

    /// <summary>The capture failed or the device went away.</summary>
    public event Action<Exception>? Failed;

    public EchoCancellationMode Mode => _mode;
    public string MicrophoneName { get; private set; } = string.Empty;
    public string SpeakersName { get; private set; } = string.Empty;

    /// <summary>True once the warm-up is over and frames are being delivered.</summary>
    public bool IsListening => _recorder != null && _sinceStart.ElapsedMilliseconds >= _warmUpMs;

    /// <summary>Whether anything queued is still being played.</summary>
    public bool IsPlaying => _queue?.HasAudio == true;

    /// <summary>Samples (at 48 kHz) played since the stream started, for mapping audio to spoken words.</summary>
    public long PlayedSamples => _queue?.PlayedSamples ?? 0;

    public void Start()
    {
        AutomatonDebug.Log($"[LIVEVOICE] DuplexAudio.Start: Entry - mode={_mode}, warmUp={_warmUpMs}ms");
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_recorder != null)
        {
            AutomatonDebug.Log("[LIVEVOICE] DuplexAudio.Start: Exit - already running");
            return;
        }

        try
        {
            StartStreams();
        }
        catch (NotSupportedException ex) when (_mode == EchoCancellationMode.Windows && _fallBackFromWindowsAec)
        {
            // Windows' AEC needs a capture endpoint whose effect takes a loopback reference; many
            // do not. WebRTC's works on any microphone, because we hand it the reference ourselves.
            var next = WebRtcAudioProcessor.IsAvailable ? EchoCancellationMode.WebRtc : EchoCancellationMode.Off;
            AutomatonDebug.LogWarning($"[LIVEVOICE] DuplexAudio.Start: the microphone cannot take Windows echo cancellation ({ex.Message}); starting with {next}");
            Stop();
            _mode = next;
            StartStreams();
        }
    }

    private void StartStreams()
    {
        _enumerator = new MMDeviceEnumerator();
        var mic = AudioDevices.Resolve(_enumerator, DataFlow.Capture, _microphoneId);
        var speakers = AudioDevices.Resolve(_enumerator, DataFlow.Render, _speakersId);
        MicrophoneName = mic.FriendlyName;
        SpeakersName = speakers.FriendlyName;

        if (_mode == EchoCancellationMode.WebRtc)
        {
            _webRtc = new WebRtcAudioProcessor(CaptureRate, PlaybackRate);
        }

        // Playback first, so the echo canceller has a reference from the very first frame.
        _queue = new PlaybackQueue(PlaybackRate, _webRtc);
        _player = new WasapiPlayerBuilder().WithDevice(speakers).Build();
        _player.Init(new SampleToWaveProvider(_queue));
        _player.Play();

        // Raw mode (no Windows processing) for WebRTC's canceller and for none, so nothing on the
        // device fights ours; Windows' mode takes the speakers as its echo reference instead.
        var raw = _mode != EchoCancellationMode.Windows;
        _recorder = BuildRecorder(mic, speakers, raw);
        _captureFrames.Reset();
        _sinceStart.Restart();
        try
        {
            _recorder.StartRecording();
        }
        catch (Exception ex) when (raw && IsRawModeUnsupported(ex))
        {
            // A Bluetooth headset's hands-free mic, among others, offers only its processed
            // stream. Recording that is still right: its own processing is the headset's business.
            AutomatonDebug.LogWarning($"[LIVEVOICE] DuplexAudio.Start: '{MicrophoneName}' has no raw mode ({ex.Message}); recording its processed stream");
            DisposeRecorder();
            raw = false;
            _recorder = BuildRecorder(mic, speakers, raw);
            _sinceStart.Restart();
            _recorder.StartRecording();
        }

        if (_webRtc != null)
        {
            // Output buffering plus input buffering; AEC3 refines the estimate itself.
            _webRtc.StreamDelayMs = _player.LatencyMilliseconds + _recorder.LatencyMilliseconds;
        }

        AutomatonDebug.Log($"[LIVEVOICE] DuplexAudio.Start: Exit - mic '{MicrophoneName}' as {_recorder.WaveFormat}, raw={raw}, aecControl={_recorder.AcousticEchoCancellationControl != null}; speakers '{SpeakersName}' latency {_player.LatencyMilliseconds}ms; webrtc={_webRtc != null}");
    }

    private WasapiRecorder BuildRecorder(MMDevice mic, MMDevice speakers, bool raw)
    {
        var builder = new WasapiRecorderBuilder()
            .WithDevice(mic)
            .WithFormat(new WaveFormat(CaptureRate, 16, 1))
            .WithBufferLength(40);
        builder = _mode == EchoCancellationMode.Windows
            ? builder.WithEchoCancellationReferenceEndpoint(speakers)
            : raw ? builder.WithRawMode() : builder;
        var recorder = builder.Build();
        recorder.DataAvailable += OnData;
        recorder.RecordingStopped += OnRecordingStopped;
        return recorder;
    }

    private void DisposeRecorder()
    {
        if (_recorder == null)
        {
            return;
        }

        _recorder.DataAvailable -= OnData;
        _recorder.RecordingStopped -= OnRecordingStopped;
        _recorder.Dispose();
        _recorder = null;
    }

    /// <summary>AUDCLNT_E_RAW_MODE_UNSUPPORTED (0x88890027): the endpoint offers no unprocessed stream.</summary>
    private static bool IsRawModeUnsupported(Exception ex) =>
        ex.HResult == unchecked((int)0x88890027) ||
        ex.Message.Contains("Raw mode is not supported", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Queues audio to play. Any rate or channel count; it is converted to 48 kHz mono. Returns where
    /// it starts and how long it is, in <see cref="PlayedSamples"/> terms, so a caller can tell from
    /// the playback position how much of it has been heard.
    /// </summary>
    public (long StartSample, long Samples) Play(float[] samples, int sampleRate, int channels = 1)
    {
        if (samples == null || samples.Length == 0)
        {
            return (PlayedSamples, 0);
        }

        var queue = _queue ?? throw new InvalidOperationException("DuplexAudio is not started.");
        var converted = ToPlaybackFormat(samples, sampleRate, channels);
        return (queue.Enqueue(converted), converted.Length);
    }

    /// <summary>Stops whatever is playing at once and drops everything queued (barge-in).</summary>
    public void FlushPlayback()
    {
        var dropped = _queue?.Clear() ?? 0;
        AutomatonDebug.Log($"[LIVEVOICE] DuplexAudio.FlushPlayback: dropped {dropped} queued samples ({dropped * 1000L / PlaybackRate} ms)");
    }

    public void Stop()
    {
        AutomatonDebug.Log("[LIVEVOICE] DuplexAudio.Stop: Entry");
        if (_recorder != null)
        {
            _recorder.DataAvailable -= OnData;
            _recorder.RecordingStopped -= OnRecordingStopped;
            try
            {
                _recorder.StopRecording();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"[LIVEVOICE] DuplexAudio.Stop: recorder stop threw {ex.Message}");
            }

            _recorder.Dispose();
            _recorder = null;
        }

        if (_player != null)
        {
            try
            {
                _player.Stop();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"[LIVEVOICE] DuplexAudio.Stop: player stop threw {ex.Message}");
            }

            _player.Dispose();
            _player = null;
        }

        _queue = null;
        _webRtc?.Dispose();
        _webRtc = null;
        _enumerator?.Dispose();
        _enumerator = null;
        AutomatonDebug.Log("[LIVEVOICE] DuplexAudio.Stop: Exit");
    }

    private void OnData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        try
        {
            _captureFrames.AddPcm16(buffer, OnFrame);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[LIVEVOICE] DuplexAudio.OnData: {ex.GetType().Name}: {ex.Message}");
            Failed?.Invoke(ex);
        }
    }

    private void OnFrame(float[] frame)
    {
        // Even during the warm-up the frame goes through WebRTC, so the canceller has converged by
        // the time anything is delivered.
        _webRtc?.ProcessCapture(frame);
        if (_sinceStart.ElapsedMilliseconds < _warmUpMs)
        {
            return;
        }

        FrameCaptured?.Invoke(frame);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception == null)
        {
            return;
        }

        AutomatonDebug.LogError($"[LIVEVOICE] DuplexAudio: capture stopped with {e.Exception.GetType().Name}: {e.Exception.Message}");
        Failed?.Invoke(e.Exception);
    }

    /// <summary>Converts to 48 kHz mono floats with NAudio's WDL resampler.</summary>
    public static float[] ToPlaybackFormat(float[] samples, int sampleRate, int channels)
    {
        ISampleProvider source = new ArraySampleProvider(samples, sampleRate, Math.Max(1, channels));
        if (channels == 2)
        {
            source = new StereoToMonoSampleProvider(source);
        }
        else if (channels > 2)
        {
            throw new NotSupportedException($"{channels}-channel audio is not supported.");
        }

        if (sampleRate != PlaybackRate)
        {
            source = new WdlResamplingSampleProvider(source, PlaybackRate);
        }

        // In long: samples x 48000 overflows int past ~1.9 s of 24 kHz speech (a real 3 s sentence
        // threw here in the phase 5 test).
        var expected = (long)samples.Length * PlaybackRate / Math.Max(1, sampleRate) / Math.Max(1, channels) + 1024;
        var output = new List<float>((int)Math.Min(expected, int.MaxValue / 2));
        var buffer = new float[4096];
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            output.AddRange(buffer.AsSpan(0, read));
        }

        return output.ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Stop();
        _disposed = true;
    }

    /// <summary>A fixed array as a sample source, for resampling.</summary>
    private sealed class ArraySampleProvider : ISampleProvider
    {
        private readonly float[] _samples;
        private int _position;

        public ArraySampleProvider(float[] samples, int sampleRate, int channels)
        {
            _samples = samples;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            var count = Math.Min(buffer.Length, _samples.Length - _position);
            _samples.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
    }

    /// <summary>
    /// The speakers' source: queued speech, then silence, for ever. Every 10 ms that goes to the
    /// device is also handed to WebRTC as the echo reference.
    /// </summary>
    private sealed class PlaybackQueue : ISampleProvider
    {
        private readonly object _gate = new();
        private readonly Queue<float[]> _chunks = new();
        private readonly WebRtcAudioProcessor? _webRtc;
        private readonly FrameAccumulator _renderFrames;
        private float[]? _current;
        private int _currentPosition;
        private long _queued;

        public PlaybackQueue(int sampleRate, WebRtcAudioProcessor? webRtc)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
            _webRtc = webRtc;
            _renderFrames = new FrameAccumulator(sampleRate / 100);
        }

        public WaveFormat WaveFormat { get; }

        public long PlayedSamples { get; private set; }

        public bool HasAudio
        {
            get
            {
                lock (_gate)
                {
                    return _queued > 0;
                }
            }
        }

        /// <summary>Queues samples; returns the <see cref="PlayedSamples"/> value at which they start.</summary>
        public long Enqueue(float[] samples)
        {
            lock (_gate)
            {
                var start = PlayedSamples + _queued;
                _chunks.Enqueue(samples);
                _queued += samples.Length;
                return start;
            }
        }

        public long Clear()
        {
            lock (_gate)
            {
                var dropped = _queued;
                _chunks.Clear();
                _current = null;
                _currentPosition = 0;
                _queued = 0;
                return dropped;
            }
        }

        public int Read(Span<float> buffer)
        {
            var written = 0;
            lock (_gate)
            {
                while (written < buffer.Length)
                {
                    if (_current == null || _currentPosition >= _current.Length)
                    {
                        if (_chunks.Count == 0)
                        {
                            break;
                        }

                        _current = _chunks.Dequeue();
                        _currentPosition = 0;
                    }

                    var count = Math.Min(buffer.Length - written, _current.Length - _currentPosition);
                    _current.AsSpan(_currentPosition, count).CopyTo(buffer[written..]);
                    _currentPosition += count;
                    written += count;
                    _queued -= count;
                }

                // In the same lock as the queue count, so Enqueue always sees the two agree.
                PlayedSamples += written;
            }

            // Silence for the rest: the stream never ends while live voice is on.
            buffer[written..].Clear();
            if (_webRtc != null)
            {
                _renderFrames.Add(buffer, frame => _webRtc.ProcessRender(frame));
            }

            return buffer.Length;
        }
    }
}
