using System.Diagnostics;
using System.Threading.Channels;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Voice;

namespace Automaton.UI.Services.LiveVoice;

/// <summary>
/// A phone's microphone and speaker, over the Director socket (LIVEVOICE.md §10i). The phone
/// streams 40 ms frames of 16 kHz PCM up (director_live_audio) and plays the sentences sent down
/// (director_live_speech). Its echo cancellation is its own (VOICE_COMMUNICATION).
///
/// Playback is counted per generation. Each sentence goes at the end of what this generation has
/// sent. The phone's streaming track does not advance while starved, so its "played" report,
/// every 100 ms while speaking, is on the same timeline. A barge-in starts a new generation, and
/// the phone drops anything late from the old one.
///
/// Everything sent goes through one queue, so a flush can never overtake the speech before it.
/// </summary>
public sealed class RemoteLiveVoiceAudio : ILiveVoiceAudio
{
    private readonly IDirectorRemoteTransport _transport;
    private readonly string _deviceId;
    private readonly Func<long> _nowMs;
    private readonly Channel<(string Type, object Body, byte[]? Payload)> _outbox =
        Channel.CreateUnbounded<(string, object, byte[]?)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly object _gate = new();

    private Task _sender = Task.CompletedTask;
    private bool _running;
    private int _generation;
    private long _queuedEnd;
    private long _played;
    private long _lastActivityMs;
    private long _expectedSeq;

    /// <param name="nowMs">A millisecond clock; tests supply their own.</param>
    public RemoteLiveVoiceAudio(IDirectorRemoteTransport transport, string deviceId, string deviceName, EchoCancellationMode mode, Func<long>? nowMs = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            throw new ArgumentException("The client device id is required.", nameof(deviceId));
        }

        _deviceId = deviceId;
        MicrophoneName = string.IsNullOrWhiteSpace(deviceName) ? "the phone" : deviceName;
        Mode = mode;
        var clock = Stopwatch.StartNew();
        _nowMs = nowMs ?? (() => clock.ElapsedMilliseconds);
    }

    public event Action<float[]>? FrameCaptured;

    public event Action<Exception>? Failed;

    public EchoCancellationMode Mode { get; }

    public string MicrophoneName { get; }

    public string SpeakersName => MicrophoneName;

    public int PlaybackRate => DirectorLiveAudioFormats.SpeechSampleRate;

    /// <summary>The playback generation now current.</summary>
    public int Generation
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    /// <summary>
    /// Something sent has not been reported played - unless the phone has said nothing for
    /// <see cref="DirectorLiveAudioFormats.PlayedReportTimeoutMs"/>, when it is assumed gone quiet.
    /// </summary>
    public bool IsPlaying
    {
        get
        {
            lock (_gate)
            {
                return _played < _queuedEnd && _nowMs() - _lastActivityMs < DirectorLiveAudioFormats.PlayedReportTimeoutMs;
            }
        }
    }

    public long PlayedSamples
    {
        get
        {
            lock (_gate)
            {
                return _played;
            }
        }
    }

    public void Start()
    {
        AutomatonDebug.Log($"[LIVEVOICE] RemoteLiveVoiceAudio.Start: phone {_deviceId} ('{MicrophoneName}'), echo {Mode}");
        lock (_gate)
        {
            if (_running)
            {
                return;
            }

            _running = true;
            _lastActivityMs = _nowMs();
        }

        _sender = Task.Run(SendLoopAsync);
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_running)
            {
                return;
            }

            _running = false;
        }

        _outbox.Writer.TryComplete();
        AutomatonDebug.Log($"[LIVEVOICE] RemoteLiveVoiceAudio.Stop: phone {_deviceId}");
    }

    public (long StartSample, long Samples) Play(float[] samples, int sampleRate, int channels = 1)
    {
        if (samples == null || samples.Length == 0)
        {
            return (PlayedSamples, 0);
        }

        var speech = ToSpeechFormat(samples, sampleRate, channels);
        long start;
        int generation;
        lock (_gate)
        {
            if (!_running)
            {
                throw new InvalidOperationException("RemoteLiveVoiceAudio is not started.");
            }

            start = _queuedEnd;
            _queuedEnd += speech.Length;
            generation = _generation;
            _lastActivityMs = _nowMs();
        }

        var body = new DirectorLiveSpeechBody { Generation = generation, StartSample = start, SampleRate = PlaybackRate };
        _outbox.Writer.TryWrite((ConnectionMessageTypes.DirectorLiveSpeech, body, ToPcm16(speech)));
        AutomatonDebug.Log($"[LIVEVOICE] RemoteLiveVoiceAudio.Play: {speech.Length} samples at {start} in generation {generation}");
        return (start, speech.Length);
    }

    public void FlushPlayback()
    {
        int generation;
        long dropped;
        lock (_gate)
        {
            dropped = Math.Max(0, _queuedEnd - _played);
            _generation++;
            generation = _generation;
            _queuedEnd = 0;
            _played = 0;
        }

        _outbox.Writer.TryWrite((ConnectionMessageTypes.DirectorLiveFlush, new DirectorLiveFlushBody { Generation = generation }, null));
        AutomatonDebug.Log($"[LIVEVOICE] RemoteLiveVoiceAudio.FlushPlayback: generation {generation}, about {dropped * 1000L / PlaybackRate} ms dropped");
    }

    /// <summary>A director_live_audio frame arrived. Call it in arrival order (on the socket's thread).</summary>
    public void OnAudioFrame(long seq, byte[]? pcm16)
    {
        if (pcm16 == null || pcm16.Length < 2)
        {
            AutomatonDebug.LogWarning($"[LIVEVOICE] RemoteLiveVoiceAudio.OnAudioFrame: frame {seq} is empty");
            return;
        }

        if (seq != _expectedSeq)
        {
            AutomatonDebug.LogWarning($"[LIVEVOICE] RemoteLiveVoiceAudio.OnAudioFrame: expected frame {_expectedSeq}, got {seq} ({seq - _expectedSeq} missing)");
        }

        _expectedSeq = seq + 1;
        var samples = FromPcm16(pcm16);

        // Frames of 10 ms, as the local microphone gives them.
        for (var i = 0; i < samples.Length; i += 160)
        {
            var length = Math.Min(160, samples.Length - i);
            var frame = new float[length];
            Array.Copy(samples, i, frame, 0, length);
            FrameCaptured?.Invoke(frame);
        }
    }

    /// <summary>A director_live_played report arrived. One from an older generation is ignored.</summary>
    public void OnPlayed(int generation, long played)
    {
        lock (_gate)
        {
            if (generation != _generation)
            {
                return;
            }

            _played = Math.Clamp(played, _played, _queuedEnd);
            _lastActivityMs = _nowMs();
        }
    }

    /// <summary>The phone stopped live voice, or went away.</summary>
    public void OnClientGone(string reason)
    {
        AutomatonDebug.LogWarning($"[LIVEVOICE] RemoteLiveVoiceAudio.OnClientGone: {reason}");
        Failed?.Invoke(new IOException(string.IsNullOrWhiteSpace(reason) ? "The phone went away." : reason));
    }

    private async Task SendLoopAsync()
    {
        await foreach (var (type, body, payload) in _outbox.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                if (payload == null)
                {
                    await _transport.SendAsync(type, body, _deviceId).ConfigureAwait(false);
                }
                else
                {
                    await _transport.SendBinaryAsync(type, body, payload, _deviceId).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[LIVEVOICE] RemoteLiveVoiceAudio.SendLoopAsync: {type} to {_deviceId} failed - {ex.GetType().Name}: {ex.Message}");
                Failed?.Invoke(ex);
            }
        }
    }

    /// <summary>Mono at the speech rate, resampled linearly if it came at another (Kokoro already sends 24 kHz).</summary>
    public static float[] ToSpeechFormat(float[] samples, int sampleRate, int channels)
    {
        ArgumentNullException.ThrowIfNull(samples);
        channels = Math.Max(1, channels);
        var frames = samples.Length / channels;
        var mono = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++)
            {
                sum += samples[i * channels + c];
            }

            mono[i] = sum / channels;
        }

        var rate = DirectorLiveAudioFormats.SpeechSampleRate;
        if (sampleRate <= 0 || sampleRate == rate || mono.Length == 0)
        {
            return mono;
        }

        var outLength = (int)((long)mono.Length * rate / sampleRate);
        var resampled = new float[outLength];
        for (var i = 0; i < outLength; i++)
        {
            var position = (double)i * sampleRate / rate;
            var index = (int)position;
            var fraction = (float)(position - index);
            var next = Math.Min(index + 1, mono.Length - 1);
            resampled[i] = mono[index] + (mono[next] - mono[index]) * fraction;
        }

        return resampled;
    }

    public static byte[] ToPcm16(float[] samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var value = (short)Math.Round(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
            bytes[i * 2] = (byte)value;
            bytes[i * 2 + 1] = (byte)(value >> 8);
        }

        return bytes;
    }

    public static float[] FromPcm16(byte[] pcm16)
    {
        ArgumentNullException.ThrowIfNull(pcm16);
        var samples = new float[pcm16.Length / 2];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8)) / 32768f;
        }

        return samples;
    }

    public void Dispose()
    {
        Stop();
    }
}
