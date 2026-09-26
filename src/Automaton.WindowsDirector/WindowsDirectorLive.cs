using System.Diagnostics;
using System.Threading.Channels;
using Automaton.Core.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using Automaton.UI.Services.LiveVoice;

namespace Automaton.WindowsDirector;

/// <summary>
/// Live voice on the Windows Director (LIVEVOICE.md §10i): this PC's microphone streams to the
/// Director host in 40 ms frames and the host's sentences stream back to play, both at once, so
/// the person can talk over the Director. The host does the listening and thinking.
///
/// The sound runs through <see cref="DuplexAudio"/>, linked in from Automaton.UI: Windows' echo
/// cancellation referenced to the speakers, falling back to WebRTC's on a microphone that cannot
/// take it, and none when the output is worn on the head.
///
/// Playback is counted per generation, as the host expects. The duplex stream counts only real
/// samples at 48 kHz (never the silence while starved), so the played position in the host's
/// 24 kHz timeline is half of what it has counted since the generation began.
/// </summary>
public sealed class WindowsDirectorLive : IDisposable
{
    private const int FrameSamples = DirectorLiveAudioFormats.CaptureFrameSamples;

    private readonly DirectorSession _session;
    private readonly Func<string?> _microphoneName;
    private readonly object _gate = new();
    private readonly float[] _frame = new float[FrameSamples];

    private ILiveVoiceAudio? _audio;
    private readonly Func<EchoCancellationMode, string?, ILiveVoiceAudio> _audioFactory;
    private Channel<byte[]>? _outbox;
    private CancellationTokenSource? _cts;
    private Task _sender = Task.CompletedTask;
    private Task _reporter = Task.CompletedTask;
    private int _filled;
    private int _generation;
    private long _base;
    private long _written;
    private long _reported;
    private bool _starting;
    private bool _on;
    private long _ratio = 2;

    /// <param name="microphoneName">The microphone chosen in settings (a WaveIn name), or null for the Windows default.</param>
    /// <param name="audioFactory">
    /// Builds the sound from the echo mode and the microphone's endpoint id. Null (the default) is
    /// this PC's microphone and speakers through <see cref="DuplexAudio"/>; a check supplies its own.
    /// </param>
    public WindowsDirectorLive(DirectorSession session, Func<string?> microphoneName, Func<EchoCancellationMode, string?, ILiveVoiceAudio>? audioFactory = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _microphoneName = microphoneName ?? throw new ArgumentNullException(nameof(microphoneName));
        _audioFactory = audioFactory ?? ((mode, microphoneId) =>
            new DuplexAudio(mode, new LiveVoiceConfig().ResolveWarmUpMs(mode), microphoneId, speakersId: null));
        _session.LiveStarted += OnLiveStarted;
        _session.LiveStopped += OnLiveStopped;
        _session.LiveSpeech += OnLiveSpeech;
        _session.LiveFlush += OnLiveFlush;
        _session.LiveState += OnLiveState;
        _session.LiveHeard += OnLiveHeard;
    }

    /// <summary>The state word and the line to show. Raised off the game loop.</summary>
    public event Action<string, string>? StatusChanged;

    /// <summary>What the Director heard, once a turn ends. Raised off the game loop.</summary>
    public event Action<string>? Heard;

    /// <summary>Live voice turned on (true) or off (false, with the reason). Raised off the game loop.</summary>
    public event Action<bool, string>? Changed;

    public bool IsOn
    {
        get
        {
            lock (_gate)
            {
                return _on || _starting;
            }
        }
    }

    /// <summary>Opens the microphone and speakers and asks the host to start. False if either would not open.</summary>
    public async Task<bool> StartAsync()
    {
        AutomatonDebug.LogInfo("WindowsDirectorLive.StartAsync: Entry");
        lock (_gate)
        {
            if (_on || _starting)
            {
                AutomatonDebug.LogWarning("WindowsDirectorLive.StartAsync: Exit - already on");
                return true;
            }

            _starting = true;
        }

        if (!_session.IsAttached)
        {
            Finish("Not attached to a Director, so live voice cannot start.");
            return false;
        }

        // A headset or headphones cannot be heard by the microphone: nothing to cancel.
        var worn = AudioDevices.IsWornOnTheHead(null);
        var mode = worn ? EchoCancellationMode.Off : EchoCancellationMode.Windows;
        var microphoneId = ResolveMicrophone();
        var audio = _audioFactory(mode, microphoneId);
        var outbox = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        var cts = new CancellationTokenSource();

        try
        {
            audio.FrameCaptured += OnFrame;
            audio.Failed += OnAudioFailed;
            audio.Start();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsDirectorLive.StartAsync: the audio would not open - {ex.GetType().Name}: {ex.Message}");
            audio.Dispose();
            cts.Dispose();
            Finish($"The microphone or speakers could not be opened: {ex.Message}");
            return false;
        }

        lock (_gate)
        {
            _audio = audio;
            _outbox = outbox;
            _cts = cts;
            _filled = 0;
            _generation = 0;
            _base = audio.PlayedSamples;
            _written = 0;
            _reported = 0;
        }

        _sender = Task.Run(() => SendLoopAsync(outbox, cts.Token));
        _reporter = Task.Run(() => ReportLoopAsync(cts.Token));

        var echo = audio.Mode == EchoCancellationMode.Off ? DirectorLiveEcho.None : DirectorLiveEcho.Platform;
        // The host adds the echo cancellation to its status line itself.
        var route = audio.SpeakersName;
        // The playback timeline is at the audio's rate; the host's is at the speech rate.
        _ratio = Math.Max(1, audio.PlaybackRate / DirectorLiveAudioFormats.SpeechSampleRate);
        StatusChanged?.Invoke("starting", "Starting live voice…");
        if (!await _session.StartLiveAsync(echo, route).ConfigureAwait(false))
        {
            Teardown("The Director could not be reached.", tellHost: false);
            return false;
        }

        AutomatonDebug.LogInfo($"WindowsDirectorLive.StartAsync: Exit - asked the host (mic '{audio.MicrophoneName}', speakers '{audio.SpeakersName}', echo {audio.Mode})");
        return true;
    }

    /// <summary>Ends live voice from this side. Safe when off.</summary>
    public void Stop(string reason)
    {
        AutomatonDebug.LogInfo($"WindowsDirectorLive.Stop: {reason}");
        Teardown(reason, tellHost: true);
    }

    /// <summary>
    /// The settings name a WaveIn device, whose names Windows cuts to 31 characters; live voice
    /// opens endpoints by id. Matched by name either way round; no match is the Windows default.
    /// </summary>
    private string? ResolveMicrophone()
    {
        var name = _microphoneName();
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var match = AudioDevices.List(capture: true)
            .Where(device => device.Id.Length > 0)
            .FirstOrDefault(device =>
                device.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(device.Name, StringComparison.OrdinalIgnoreCase));
        AutomatonDebug.LogInfo($"WindowsDirectorLive.ResolveMicrophone: '{name}' -> {(match == null ? "the Windows default" : $"'{match.Name}'")}");
        return match?.Id;
    }

    /// <summary>10 ms frames from the microphone, gathered into 40 ms PCM16 frames for the socket.</summary>
    private void OnFrame(float[] frame)
    {
        Channel<byte[]>? outbox;
        byte[]? ready = null;
        lock (_gate)
        {
            outbox = _outbox;
            if (outbox == null)
            {
                return;
            }

            var offset = 0;
            while (offset < frame.Length)
            {
                var count = Math.Min(FrameSamples - _filled, frame.Length - offset);
                Array.Copy(frame, offset, _frame, _filled, count);
                _filled += count;
                offset += count;
                if (_filled == FrameSamples)
                {
                    ready = ToPcm16(_frame);
                    _filled = 0;
                    outbox.Writer.TryWrite(ready);
                }
            }
        }
    }

    private async Task SendLoopAsync(Channel<byte[]> outbox, CancellationToken token)
    {
        try
        {
            await foreach (var pcm in outbox.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                await _session.SendLiveAudioAsync(pcm).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsDirectorLive.SendLoop: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Every 100 ms, while there is speech in hand, tells the host how far it has got.</summary>
    private async Task ReportLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(DirectorLiveAudioFormats.PlayedReportIntervalMs, token).ConfigureAwait(false);

                int generation;
                long played;
                lock (_gate)
                {
                    var audio = _audio;
                    if (audio == null || _written == 0)
                    {
                        continue;
                    }

                    played = Math.Clamp((audio.PlayedSamples - _base) / _ratio, 0, _written);
                    if (played == _reported)
                    {
                        continue;
                    }

                    _reported = played;
                    generation = _generation;
                }

                await _session.ReportLivePlayedAsync(generation, played).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsDirectorLive.ReportLoop: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnLiveStarted(bool accepted, string message)
    {
        if (!accepted)
        {
            AutomatonDebug.LogWarning($"WindowsDirectorLive: the host refused - {message}");
            Teardown(string.IsNullOrWhiteSpace(message) ? "The Director refused live voice." : message, tellHost: false);
            return;
        }

        lock (_gate)
        {
            if (!_starting)
            {
                return;
            }

            _on = true;
            _starting = false;
        }

        AutomatonDebug.LogInfo($"WindowsDirectorLive: live - {message}");
        Changed?.Invoke(true, message);
    }

    private void OnLiveStopped(string reason) => Teardown(reason, tellHost: false);

    /// <summary>A sentence from the host: played at once unless it belongs to a generation already flushed.</summary>
    private void OnLiveSpeech(DirectorLiveSpeechBody body, byte[] pcm)
    {
        lock (_gate)
        {
            var audio = _audio;
            if (audio == null || body.Generation != _generation)
            {
                AutomatonDebug.Log($"WindowsDirectorLive.OnLiveSpeech: dropped (generation {body.Generation}, current {_generation})");
                return;
            }

            var samples = FromPcm16(pcm);
            audio.Play(samples, body.SampleRate);
            _written += samples.Length;
        }
    }

    /// <summary>The person talked over the reply: silence at once and count the new generation from zero.</summary>
    private void OnLiveFlush(int generation)
    {
        lock (_gate)
        {
            var audio = _audio;
            audio?.FlushPlayback();
            _generation = generation;
            _base = audio?.PlayedSamples ?? 0;
            _written = 0;
            _reported = 0;
        }

        AutomatonDebug.LogInfo($"WindowsDirectorLive.OnLiveFlush: generation {generation}");
    }

    private void OnLiveState(DirectorLiveStateBody state)
    {
        var line = string.IsNullOrWhiteSpace(state.Partial) ? state.Detail : $"“{state.Partial}”";
        StatusChanged?.Invoke(state.State ?? string.Empty, line ?? string.Empty);
    }

    private void OnLiveHeard(string text) => Heard?.Invoke(text);

    private void OnAudioFailed(Exception ex) => Stop($"The microphone or speakers stopped: {ex.Message}");

    private void Teardown(string reason, bool tellHost)
    {
        ILiveVoiceAudio? audio;
        CancellationTokenSource? cts;
        Channel<byte[]>? outbox;
        bool wasOn;
        lock (_gate)
        {
            audio = _audio;
            cts = _cts;
            outbox = _outbox;
            _audio = null;
            _cts = null;
            _outbox = null;
            wasOn = _on || _starting;
        }

        outbox?.Writer.TryComplete();
        cts?.Cancel();
        if (tellHost && wasOn)
        {
            _ = _session.StopLiveAsync(reason);
        }

        if (audio != null)
        {
            audio.FrameCaptured -= OnFrame;
            audio.Failed -= OnAudioFailed;
            try
            {
                audio.Dispose();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"WindowsDirectorLive.Teardown: closing the audio threw {ex.Message}");
            }
        }

        cts?.Dispose();
        Finish(reason);
    }

    private void Finish(string reason)
    {
        bool wasOn;
        lock (_gate)
        {
            wasOn = _on || _starting;
            _on = false;
            _starting = false;
        }

        AutomatonDebug.LogInfo($"WindowsDirectorLive: off - {reason}");
        if (wasOn)
        {
            Changed?.Invoke(false, reason);
        }
    }

    private static byte[] ToPcm16(float[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var value = (short)Math.Round(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
            bytes[i * 2] = (byte)value;
            bytes[i * 2 + 1] = (byte)(value >> 8);
        }

        return bytes;
    }

    private static float[] FromPcm16(byte[] pcm)
    {
        var samples = new float[pcm.Length / 2];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8)) / 32768f;
        }

        return samples;
    }

    public void Dispose()
    {
        Stop("The Windows Director is closing.");
        _session.LiveStarted -= OnLiveStarted;
        _session.LiveStopped -= OnLiveStopped;
        _session.LiveSpeech -= OnLiveSpeech;
        _session.LiveFlush -= OnLiveFlush;
        _session.LiveState -= OnLiveState;
        _session.LiveHeard -= OnLiveHeard;
    }
}
