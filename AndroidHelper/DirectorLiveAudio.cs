using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Media;
using Android.Media.Audiofx;
using Android.OS;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// The phone's side of live voice (LIVEVOICE.md §10i): the microphone streams to the Director
/// host in 40 ms frames and the host's sentences stream back to play, both at once.
///
/// Capture uses <c>AudioSource.VoiceCommunication</c>. Android requires a device that offers
/// echo cancellation to apply it on that path, so the phone's own voice reply is removed before
/// the audio leaves; the platform's <see cref="AcousticEchoCanceler"/> and
/// <see cref="NoiseSuppressor"/> are switched on explicitly as well where offered.
///
/// Playback is one streaming track, usage VoiceCommunication, so it is the echo canceller's
/// reference. It is counted per generation: "played" is the track head minus where it stood
/// when the generation began, reported every 100 ms while there is something to play. A flush
/// (the person talked over it) stops it at once and starts the next generation.
///
/// The sound goes to a connected headset if there is one, and otherwise to the loudspeaker -
/// not the earpiece, which is where call-mode audio goes by default.
/// </summary>
public sealed class DirectorLiveAudio : IDisposable
{
    private const int CaptureRate = DirectorLiveAudioFormats.CaptureSampleRate;
    private const int SpeechRate = DirectorLiveAudioFormats.SpeechSampleRate;
    private const int FrameBytes = DirectorLiveAudioFormats.CaptureFrameSamples * 2;

    private readonly Context _context;
    private readonly object _gate = new();
    private readonly object _trackGate = new();
    private readonly BlockingCollection<(int Generation, byte[] Pcm)> _pieces = new();

    private AudioRecord? _recorder;
    private AudioTrack? _track;
    private AcousticEchoCanceler? _echoCanceler;
    private NoiseSuppressor? _noiseSuppressor;
    private AudioManager? _manager;
    private AudioFocusRequestClass? _focus;
    private Mode _previousMode = Mode.Normal;
    private CancellationTokenSource? _cts;
    private Task _captureTask = Task.CompletedTask;
    private Task _writerTask = Task.CompletedTask;
    private Task _reporterTask = Task.CompletedTask;

    private int _generation;
    private long _base;
    private long _written;
    private long _played;
    private bool _running;

    public DirectorLiveAudio(Context context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>The microphone or speaker failed. Raised off the UI thread.</summary>
    public event Action<string>? Problem;

    /// <summary>Where the sound goes: "speaker", "bluetooth", "wired" or "usb".</summary>
    public string Route { get; private set; } = "speaker";

    /// <summary><see cref="DirectorLiveEcho.Platform"/> when the capture path cancels echo, else <see cref="DirectorLiveEcho.None"/>.</summary>
    public string Echo { get; private set; } = DirectorLiveEcho.Platform;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _running;
            }
        }
    }

    /// <summary>
    /// Routes the sound, opens the microphone and the speaker, and starts streaming. Each 40 ms
    /// frame goes to <paramref name="sendFrame"/> in order; playback progress goes to
    /// <paramref name="reportPlayed"/>. False if either device would not open.
    /// </summary>
    public bool Start(Func<byte[], Task> sendFrame, Func<int, long, Task> reportPlayed)
    {
        AutomatonDebug.LogInfo("DirectorLiveAudio.Start: Entry");
        ArgumentNullException.ThrowIfNull(sendFrame);
        ArgumentNullException.ThrowIfNull(reportPlayed);

        lock (_gate)
        {
            if (_running)
            {
                AutomatonDebug.LogWarning("DirectorLiveAudio.Start: Exit - already running");
                return true;
            }
        }

        try
        {
            RouteForConversation();

            var track = BuildTrack();
            if (track == null)
            {
                RestoreRouting();
                return false;
            }

            var recorder = BuildRecorder();
            if (recorder == null)
            {
                ReleaseTrack(track);
                RestoreRouting();
                return false;
            }

            AttachEffects(recorder.AudioSessionId);

            var cts = new CancellationTokenSource();
            lock (_gate)
            {
                _track = track;
                _recorder = recorder;
                _cts = cts;
                _generation = 0;
                _written = 0;
                _played = 0;
                _running = true;
            }

            track.Play();
            _base = Head(track);
            recorder.StartRecording();

            _captureTask = Task.Run(() => CaptureLoopAsync(recorder, sendFrame, cts.Token));
            _writerTask = Task.Run(() => WriterLoop(cts.Token));
            _reporterTask = Task.Run(() => ReporterLoopAsync(reportPlayed, cts.Token));

            AutomatonDebug.LogInfo($"DirectorLiveAudio.Start: Exit - live, route={Route}, echo={Echo}");
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorLiveAudio.Start: failed {ex.GetType().Name}: {ex.Message}");
            Stop();
            return false;
        }
    }

    /// <summary>Closes the microphone and the speaker and puts the routing back. Safe to call twice.</summary>
    public void Stop()
    {
        AutomatonDebug.LogInfo("DirectorLiveAudio.Stop: Entry");
        AudioRecord? recorder;
        AudioTrack? track;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            recorder = _recorder;
            track = _track;
            cts = _cts;
            _recorder = null;
            _track = null;
            _cts = null;
            _running = false;
        }

        cts?.Cancel();
        while (_pieces.TryTake(out _))
        {
        }

        try
        {
            recorder?.Stop();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"DirectorLiveAudio.Stop: recorder stop threw {ex.Message}");
        }

        // The capture loop's pending read returns once the recorder stops; wait for it before
        // releasing, so a read is never made on a released recorder.
        try
        {
            _captureTask.Wait(500);
        }
        catch (Exception)
        {
            // It logged its own ending.
        }

        recorder?.Release();
        recorder?.Dispose();

        _echoCanceler?.Release();
        _echoCanceler = null;
        _noiseSuppressor?.Release();
        _noiseSuppressor = null;

        lock (_trackGate)
        {
            if (track != null)
            {
                ReleaseTrack(track);
            }
        }

        RestoreRouting();
        cts?.Dispose();
        AutomatonDebug.LogInfo("DirectorLiveAudio.Stop: Exit");
    }

    /// <summary>A sentence to play, from the host. Dropped if it belongs to a generation already flushed.</summary>
    public void Enqueue(int generation, int sampleRate, byte[] pcm)
    {
        if (pcm == null || pcm.Length < 2 || !IsRunning)
        {
            return;
        }

        if (sampleRate != SpeechRate)
        {
            AutomatonDebug.LogWarning($"DirectorLiveAudio.Enqueue: speech at {sampleRate} Hz, expected {SpeechRate}; dropped");
            return;
        }

        _pieces.Add((generation, pcm));
    }

    /// <summary>The person talked over the reply: silence at once, drop what is queued, and count <paramref name="generation"/> from zero.</summary>
    public void Flush(int generation)
    {
        lock (_trackGate)
        {
            var track = _track;
            _generation = generation;
            _written = 0;
            Interlocked.Exchange(ref _played, 0);
            if (track == null)
            {
                return;
            }

            try
            {
                track.Pause();
                track.Flush();
                track.Play();
                _base = Head(track);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"DirectorLiveAudio.Flush: {ex.Message}");
            }
        }

        AutomatonDebug.LogInfo($"DirectorLiveAudio.Flush: generation {generation}");
    }

    private async Task CaptureLoopAsync(AudioRecord recorder, Func<byte[], Task> sendFrame, CancellationToken token)
    {
        AutomatonDebug.LogInfo("DirectorLiveAudio.CaptureLoop: Entry");
        long frames = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var frame = new byte[FrameBytes];
                var filled = 0;
                while (filled < FrameBytes && !token.IsCancellationRequested)
                {
                    var read = recorder.Read(frame, filled, FrameBytes - filled);
                    if (read < 0)
                    {
                        throw new InvalidOperationException($"the microphone read failed ({read})");
                    }

                    filled += read;
                }

                if (filled < FrameBytes)
                {
                    break;
                }

                await sendFrame(frame).ConfigureAwait(false);
                frames++;
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            AutomatonDebug.LogError($"DirectorLiveAudio.CaptureLoop: {ex.GetType().Name}: {ex.Message}");
            Problem?.Invoke($"The microphone stopped: {ex.Message}");
        }
        catch (Exception)
        {
            // Stopping.
        }

        AutomatonDebug.LogInfo($"DirectorLiveAudio.CaptureLoop: Exit - {frames} frames sent");
    }

    /// <summary>Writes sentences to the track without blocking, so a flush never waits behind a full buffer.</summary>
    private void WriterLoop(CancellationToken token)
    {
        AutomatonDebug.LogInfo("DirectorLiveAudio.WriterLoop: Entry");
        try
        {
            foreach (var (generation, pcm) in _pieces.GetConsumingEnumerable(token))
            {
                var offset = 0;
                while (offset < pcm.Length && !token.IsCancellationRequested)
                {
                    int written;
                    lock (_trackGate)
                    {
                        var track = _track;
                        if (track == null || generation != _generation)
                        {
                            break;
                        }

                        written = track.Write(pcm, offset, pcm.Length - offset, WriteMode.NonBlocking);
                        if (written < 0)
                        {
                            AutomatonDebug.LogError($"DirectorLiveAudio.WriterLoop: write failed ({written})");
                            break;
                        }

                        offset += written;
                        _written += written / 2;
                    }

                    if (written == 0)
                    {
                        Thread.Sleep(10);
                    }
                }
            }
        }
        catch (System.OperationCanceledException)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorLiveAudio.WriterLoop: {ex.GetType().Name}: {ex.Message}");
            Problem?.Invoke($"The speaker stopped: {ex.Message}");
        }

        AutomatonDebug.LogInfo("DirectorLiveAudio.WriterLoop: Exit");
    }

    /// <summary>Every 100 ms while there is speech in hand, and once more as it drains, tells the host how far it has got.</summary>
    private async Task ReporterLoopAsync(Func<int, long, Task> reportPlayed, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(DirectorLiveAudioFormats.PlayedReportIntervalMs, token).ConfigureAwait(false);

                int generation;
                long played;
                bool changed;
                lock (_trackGate)
                {
                    var track = _track;
                    if (track == null || _written == 0)
                    {
                        continue;
                    }

                    var head = Math.Clamp(Head(track) - _base, 0, _written);
                    changed = head != Interlocked.Read(ref _played);
                    Interlocked.Exchange(ref _played, head);
                    generation = _generation;
                    played = head;
                }

                if (changed)
                {
                    await reportPlayed(generation, played).ConfigureAwait(false);
                }
            }
        }
        catch (System.OperationCanceledException)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorLiveAudio.ReporterLoop: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>The track head in frames, unwrapped from Android's 32-bit counter.</summary>
    private static long Head(AudioTrack track) => (uint)track.PlaybackHeadPosition;

    private AudioRecord? BuildRecorder()
    {
        var minBuffer = AudioRecord.GetMinBufferSize(CaptureRate, ChannelIn.Mono, Android.Media.Encoding.Pcm16bit);
        if (minBuffer <= 0)
        {
            AutomatonDebug.LogError($"DirectorLiveAudio.BuildRecorder: device reported buffer size {minBuffer}");
            return null;
        }

        // Several frames of headroom: the send loop competes with the UI thread, and an overrun
        // drops audio from the middle of a sentence.
        var recorder = new AudioRecord(AudioSource.VoiceCommunication, CaptureRate, ChannelIn.Mono,
            Android.Media.Encoding.Pcm16bit, Math.Max(minBuffer * 4, FrameBytes * 8));
        if (recorder.State != State.Initialized)
        {
            AutomatonDebug.LogError($"DirectorLiveAudio.BuildRecorder: recorder state is {recorder.State}");
            recorder.Release();
            recorder.Dispose();
            return null;
        }

        AutomatonDebug.LogInfo($"DirectorLiveAudio.BuildRecorder: VoiceCommunication at {CaptureRate} Hz, buffer {Math.Max(minBuffer * 4, FrameBytes * 8)} bytes");
        return recorder;
    }

    private AudioTrack? BuildTrack()
    {
        var minBuffer = AudioTrack.GetMinBufferSize(SpeechRate, ChannelOut.Mono, Android.Media.Encoding.Pcm16bit);
        if (minBuffer <= 0)
        {
            AutomatonDebug.LogError($"DirectorLiveAudio.BuildTrack: device reported buffer size {minBuffer}");
            return null;
        }

        // About 200 ms: enough to ride out a scheduling hiccup, small enough that the head
        // position is close to what is actually leaving the speaker.
        var bufferBytes = Math.Max(minBuffer, SpeechRate / 5 * 2);
        var track = new AudioTrack.Builder()
            .SetAudioAttributes(new AudioAttributes.Builder()!
                .SetUsage(AudioUsageKind.VoiceCommunication)!
                .SetContentType(AudioContentType.Speech)!
                .Build()!)!
            .SetAudioFormat(new AudioFormat.Builder()!
                .SetEncoding(Android.Media.Encoding.Pcm16bit)!
                .SetSampleRate(SpeechRate)!
                .SetChannelMask(ChannelOut.Mono)!
                .Build()!)!
            .SetBufferSizeInBytes(bufferBytes)!
            .SetTransferMode(AudioTrackMode.Stream)!
            .Build();

        if (track.State != AudioTrackState.Initialized)
        {
            AutomatonDebug.LogError($"DirectorLiveAudio.BuildTrack: track state is {track.State}");
            ReleaseTrack(track);
            return null;
        }

        AutomatonDebug.LogInfo($"DirectorLiveAudio.BuildTrack: VoiceCommunication at {SpeechRate} Hz, buffer {bufferBytes} bytes");
        return track;
    }

    private void AttachEffects(int sessionId)
    {
        try
        {
            if (AcousticEchoCanceler.IsAvailable)
            {
                _echoCanceler = AcousticEchoCanceler.Create(sessionId);
                _echoCanceler?.SetEnabled(true);
            }

            if (NoiseSuppressor.IsAvailable)
            {
                _noiseSuppressor = NoiseSuppressor.Create(sessionId);
                _noiseSuppressor?.SetEnabled(true);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"DirectorLiveAudio.AttachEffects: {ex.Message}");
        }

        // A headset needs none; otherwise the VoiceCommunication path is the canceller even where
        // the effect is not separately exposed.
        Echo = Route == "speaker" && !AcousticEchoCanceler.IsAvailable ? DirectorLiveEcho.None : DirectorLiveEcho.Platform;
        AutomatonDebug.LogInfo($"DirectorLiveAudio.AttachEffects: aec={_echoCanceler?.Enabled == true} (available={AcousticEchoCanceler.IsAvailable}), ns={_noiseSuppressor?.Enabled == true}, echo={Echo}");
    }

    /// <summary>Call mode, audio focus, and the output: a headset if one is connected, else the loudspeaker.</summary>
    private void RouteForConversation()
    {
        if (_context.GetSystemService(Context.AudioService) is not AudioManager manager)
        {
            AutomatonDebug.LogWarning("DirectorLiveAudio.RouteForConversation: no audio manager");
            return;
        }

        _manager = manager;
        _previousMode = manager.Mode;
        manager.Mode = Mode.InCommunication;

        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
        {
            _focus = new AudioFocusRequestClass.Builder(AudioFocus.GainTransient)!
                .SetAudioAttributes(new AudioAttributes.Builder()!
                    .SetUsage(AudioUsageKind.VoiceCommunication)!
                    .SetContentType(AudioContentType.Speech)!
                    .Build()!)!
                .Build()!;
            var focus = manager.RequestAudioFocus(_focus);
            AutomatonDebug.LogInfo($"DirectorLiveAudio.RouteForConversation: focus {focus}");
        }

        if (Build.VERSION.SdkInt >= BuildVersionCodes.S)
        {
            var devices = manager.AvailableCommunicationDevices;
            var headset = devices.FirstOrDefault(device => device.Type is AudioDeviceType.BluetoothSco or AudioDeviceType.BleHeadset)
                          ?? devices.FirstOrDefault(device => device.Type is AudioDeviceType.WiredHeadset or AudioDeviceType.UsbHeadset);
            var chosen = headset ?? devices.FirstOrDefault(device => device.Type == AudioDeviceType.BuiltinSpeaker);
            Route = headset == null ? "speaker" : NameOf(headset.Type);
            var set = chosen != null && manager.SetCommunicationDevice(chosen);
            AutomatonDebug.LogInfo($"DirectorLiveAudio.RouteForConversation: {devices.Count} communication device(s); chose {chosen?.Type.ToString() ?? "none"} ('{chosen?.ProductName}') -> {set}");
            return;
        }

        // Before Android 12: speakerphone unless something is plugged in or paired.
#pragma warning disable CA1422, CS0618
        var outputs = manager.GetDevices(GetDevicesTargets.Outputs) ?? [];
        var worn = outputs.FirstOrDefault(device => device.Type is AudioDeviceType.BluetoothSco or AudioDeviceType.WiredHeadset or AudioDeviceType.WiredHeadphones or AudioDeviceType.UsbHeadset);
        Route = worn == null ? "speaker" : NameOf(worn.Type);
        manager.SpeakerphoneOn = worn == null;
#pragma warning restore CA1422, CS0618
        AutomatonDebug.LogInfo($"DirectorLiveAudio.RouteForConversation: legacy routing, route={Route}");
    }

    private void RestoreRouting()
    {
        var manager = _manager;
        if (manager == null)
        {
            return;
        }

        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.S)
            {
                manager.ClearCommunicationDevice();
            }
            else
            {
#pragma warning disable CA1422, CS0618
                manager.SpeakerphoneOn = false;
#pragma warning restore CA1422, CS0618
            }

            if (_focus != null)
            {
                manager.AbandonAudioFocusRequest(_focus);
                _focus = null;
            }

            manager.Mode = _previousMode;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"DirectorLiveAudio.RestoreRouting: {ex.Message}");
        }

        _manager = null;
        AutomatonDebug.LogInfo("DirectorLiveAudio.RestoreRouting: routing restored");
    }

    private static string NameOf(AudioDeviceType type) => type switch
    {
        AudioDeviceType.BluetoothSco or AudioDeviceType.BleHeadset => "bluetooth",
        AudioDeviceType.UsbHeadset => "usb",
        AudioDeviceType.WiredHeadset or AudioDeviceType.WiredHeadphones => "wired",
        _ => "speaker"
    };

    private static void ReleaseTrack(AudioTrack track)
    {
        try
        {
            if (track.PlayState != PlayState.Stopped)
            {
                track.Stop();
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"DirectorLiveAudio.ReleaseTrack: stop threw {ex.Message}");
        }

        track.Release();
        track.Dispose();
    }

    public void Dispose()
    {
        Stop();
        _pieces.Dispose();
    }
}
