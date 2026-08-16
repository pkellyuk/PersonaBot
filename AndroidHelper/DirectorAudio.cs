using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Media;
using Android.OS;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Director;
using Automaton.Core.Voice;

namespace AndroidHelper;

/// <summary>
/// The phone's microphone and speaker, and nothing else.
///
/// Capture is press-and-hold: it runs only between <see cref="StartCapture"/> and
/// <see cref="StopCaptureAsync"/>, so the microphone is closed the rest of the time.
/// There is no voice activity detection here on purpose - the button is the turn
/// boundary, which is more reliable than guessing and needs no tuning.
///
/// Audio leaves as 16 kHz mono 16-bit WAV, which is what whisper-server wants, so
/// nothing resamples anywhere along the link.
/// </summary>
public sealed class DirectorAudio : IDirectorAudioPlayer, IDisposable
{
    /// <summary>Anything shorter than this is a mis-tap, not speech.</summary>
    private const int MinimumClipMs = 250;

    /// <summary>
    /// A hard cap on one press. At 16 kHz mono PCM16 a minute is about 1.9 MB, and the
    /// frame is sent as a single WebSocket message - a pocket-pressed button should not
    /// grow without limit.
    /// </summary>
    private const int MaximumClipMs = 120000;

    /// <summary>
    /// How much audio the playback track holds. Small on purpose: a blocking write to a
    /// track that can hold the whole clip returns immediately, which loses the only
    /// signal we have for how far playback has actually got.
    /// </summary>
    private const int PlaybackBufferMs = 300;

    /// <summary>How often the drain loop asks the track where it has got to.</summary>
    private const int DrainPollMs = 20;

    /// <summary>
    /// Slack on top of the clip's own length before the drain gives up. Generous: being
    /// slow is normal, and cutting a reply short is the failure this whole path exists
    /// to avoid.
    /// </summary>
    private const int DrainGraceMs = 3000;

    /// <summary>
    /// How long the play head may sit still before the clip is declared silent. Well
    /// clear of a scheduling hiccup, well short of a whole sentence.
    /// </summary>
    private const int StallMs = 1500;

    private readonly Context _context;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _playbackGate = new(1, 1);

    private AudioRecord? _recorder;
    private MemoryStream? _captureBuffer;
    private Task? _captureTask;
    private CancellationTokenSource? _captureCts;

    private AudioTrack? _track;
    private CancellationTokenSource? _playbackCts;

    /// <summary>
    /// Bumped by <see cref="StopPlayback"/>. A clip that was queued behind the one being
    /// cut off carries an older generation and drops itself rather than starting to
    /// speak after the user has already moved on.
    /// </summary>
    private int _playbackGeneration;

    /// <summary>
    /// Raised when a reply could not be heard and the reason is worth telling the user -
    /// the media volume is down, the device refused a track, the clip was unreadable.
    /// Silence with no explanation is the thing that makes this feature feel broken.
    /// </summary>
    public event Action<string>? PlaybackProblem;

    public DirectorAudio(Context context)
    {
        AutomatonDebug.LogInfo("DirectorAudio: Constructor entry");

        if (context == null)
        {
            AutomatonDebug.LogError("DirectorAudio: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        _context = context.ApplicationContext ?? context;

        AutomatonDebug.LogInfo("DirectorAudio: Constructor exit");
    }

    /// <summary>True between StartCapture and StopCaptureAsync.</summary>
    public bool IsCapturing
    {
        get
        {
            lock (_stateLock)
            {
                return _recorder != null;
            }
        }
    }

    /// <summary>True while a received clip is playing.</summary>
    public bool IsPlaying => _playbackGate.CurrentCount == 0;

    /// <summary>
    /// Opens the microphone and starts accumulating. Returns false when the device
    /// refused - almost always a missing RECORD_AUDIO permission.
    /// </summary>
    public bool StartCapture(
        VoiceUtteranceEndpointOptions? endpointOptions = null,
        Action<VoiceUtteranceEndReason>? automaticEndpoint = null)
    {
        AutomatonDebug.LogInfo("DirectorAudio.StartCapture: Entry");

        lock (_stateLock)
        {
            if (_recorder != null)
            {
                AutomatonDebug.LogWarning("DirectorAudio.StartCapture: Exit - already capturing");
                return true;
            }
        }

        try
        {
            var minBuffer = AudioRecord.GetMinBufferSize(
                DirectorAudioFormats.SampleRate,
                ChannelIn.Mono,
                Android.Media.Encoding.Pcm16bit);

            if (minBuffer <= 0)
            {
                AutomatonDebug.LogError($"DirectorAudio.StartCapture: Exit - device reported buffer size {minBuffer}");
                return false;
            }

            // Four times the minimum: the read loop competes with the UI thread, and an
            // overrun silently drops audio out of the middle of a sentence.
            var bufferBytes = minBuffer * 4;

            var recorder = new AudioRecord(
                AudioSource.Mic,
                DirectorAudioFormats.SampleRate,
                ChannelIn.Mono,
                Android.Media.Encoding.Pcm16bit,
                bufferBytes);

            if (recorder.State != State.Initialized)
            {
                AutomatonDebug.LogError($"DirectorAudio.StartCapture: Exit - recorder state is {recorder.State}");
                recorder.Release();
                recorder.Dispose();
                return false;
            }

            var buffer = new MemoryStream();
            var cts = new CancellationTokenSource();

            lock (_stateLock)
            {
                _recorder = recorder;
                _captureBuffer = buffer;
                _captureCts = cts;
            }

            recorder.StartRecording();
            _captureTask = Task.Run(() => CaptureLoop(
                recorder,
                buffer,
                bufferBytes,
                cts.Token,
                endpointOptions,
                automaticEndpoint));

            AutomatonDebug.LogInfo($"DirectorAudio.StartCapture: Exit - capturing, bufferBytes={bufferBytes}");
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.StartCapture: failed: {ex.Message}");
            return false;
        }
    }

    private void CaptureLoop(
        AudioRecord recorder,
        MemoryStream buffer,
        int bufferBytes,
        CancellationToken cancellationToken,
        VoiceUtteranceEndpointOptions? endpointOptions,
        Action<VoiceUtteranceEndReason>? automaticEndpoint)
    {
        AutomatonDebug.LogInfo("DirectorAudio.CaptureLoop: Entry");

        var maximumBytes = MillisecondsToBytes(MaximumClipMs);
        var chunk = new byte[bufferBytes];
        var endpointDetector = endpointOptions == null ? null : new VoiceUtteranceEndpointDetector(endpointOptions);
        VoiceUtteranceEndReason? endReason = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = recorder.Read(chunk, 0, chunk.Length);
                if (read <= 0)
                {
                    // Negative values are AudioRecord error codes; zero means the device
                    // gave us nothing this pass. Neither is worth spinning on.
                    if (read < 0)
                    {
                        AutomatonDebug.LogError($"DirectorAudio.CaptureLoop: read returned {read}");
                        break;
                    }

                    continue;
                }

                lock (_stateLock)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length >= maximumBytes)
                    {
                        AutomatonDebug.LogWarning("DirectorAudio.CaptureLoop: hit the clip length cap, stopping");
                        break;
                    }
                }

                endReason = endpointDetector?.ObservePcm16(chunk, read, DirectorAudioFormats.SampleRate);
                if (endReason != null)
                {
                    AutomatonDebug.LogInfo($"DirectorAudio.CaptureLoop: automatic endpoint {endReason}");
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.CaptureLoop: {ex.Message}");
        }

        AutomatonDebug.LogInfo($"DirectorAudio.CaptureLoop: Exit - capturedBytes={buffer.Length}");
        if (endReason != null && !cancellationToken.IsCancellationRequested)
        {
            automaticEndpoint?.Invoke(endReason.Value);
        }
    }

    /// <summary>
    /// Closes the microphone and returns what was said, as a WAV. Returns null when the
    /// press was too short to be speech.
    /// </summary>
    public async Task<byte[]?> StopCaptureAsync()
    {
        AutomatonDebug.LogInfo("DirectorAudio.StopCaptureAsync: Entry");

        AudioRecord? recorder;
        MemoryStream? buffer;
        CancellationTokenSource? cts;
        Task? captureTask;

        lock (_stateLock)
        {
            recorder = _recorder;
            buffer = _captureBuffer;
            cts = _captureCts;
            captureTask = _captureTask;
            _recorder = null;
            _captureBuffer = null;
            _captureCts = null;
            _captureTask = null;
        }

        if (recorder == null || buffer == null)
        {
            AutomatonDebug.LogWarning("DirectorAudio.StopCaptureAsync: Exit - was not capturing");
            return null;
        }

        try
        {
            cts?.Cancel();

            if (captureTask != null)
            {
                await captureTask.ConfigureAwait(false);
            }

            recorder.Stop();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.StopCaptureAsync: stop failed: {ex.Message}");
        }
        finally
        {
            recorder.Release();
            recorder.Dispose();
            cts?.Dispose();
        }

        byte[] pcm;
        lock (_stateLock)
        {
            pcm = buffer.ToArray();
        }

        buffer.Dispose();

        var durationMs = BytesToMilliseconds(pcm.Length);
        if (durationMs < MinimumClipMs)
        {
            AutomatonDebug.LogWarning($"DirectorAudio.StopCaptureAsync: Exit - clip is only {durationMs}ms, discarding");
            return null;
        }

        var wav = WavAudio.WriteWav(
            pcm,
            DirectorAudioFormats.SampleRate,
            DirectorAudioFormats.Channels,
            DirectorAudioFormats.BitsPerSample);

        AutomatonDebug.LogInfo($"DirectorAudio.StopCaptureAsync: Exit - {durationMs}ms, wavBytes={wav.Length}");
        return wav;
    }

    /// <summary>Throws the current capture away without producing a clip.</summary>
    public async Task CancelCaptureAsync()
    {
        AutomatonDebug.LogInfo("DirectorAudio.CancelCaptureAsync: Entry");
        await StopCaptureAsync().ConfigureAwait(false);
        AutomatonDebug.LogInfo("DirectorAudio.CancelCaptureAsync: Exit");
    }

    /// <summary>
    /// Plays a received WAV, and does not return until the last sample has been heard.
    /// Utterances queue rather than overlap - two replies talking over each other is
    /// worse than waiting for the first to finish.
    /// </summary>
    public async Task PlayAsync(byte[] wav, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo($"DirectorAudio.PlayAsync: Entry - bytes={wav?.Length ?? -1}");

        if (wav == null || wav.Length == 0)
        {
            AutomatonDebug.LogWarning("DirectorAudio.PlayAsync: Exit - nothing to play");
            return;
        }

        var pcm = WavAudio.ReadPcm(wav, out var format);
        if (format == null || pcm.Length == 0)
        {
            AutomatonDebug.LogError("DirectorAudio.PlayAsync: Exit - could not read the WAV");
            PlaybackProblem?.Invoke("The reply's audio could not be read.");
            return;
        }

        if (format.BitsPerSample != 16)
        {
            AutomatonDebug.LogError($"DirectorAudio.PlayAsync: Exit - {format.BitsPerSample}-bit audio is not supported");
            PlaybackProblem?.Invoke($"The reply arrived as {format.BitsPerSample}-bit audio, which this app cannot play.");
            return;
        }

        // Taken before the wait: this clip is only stale if a stop happens after it was
        // handed to us, not if one happened before it existed.
        int generation;
        lock (_stateLock)
        {
            generation = _playbackGeneration;
        }

        await _playbackGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            lock (_stateLock)
            {
                if (_playbackGeneration != generation)
                {
                    AutomatonDebug.LogInfo("DirectorAudio.PlayAsync: Exit - superseded while queued");
                    return;
                }
            }

            await PlayOnceAsync(pcm, format, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _playbackGate.Release();
        }

        AutomatonDebug.LogInfo("DirectorAudio.PlayAsync: Exit");
    }

    /// <summary>
    /// One clip, start to finish. Split out so <see cref="PlayAsync"/> is only queueing
    /// and this is only the device.
    /// </summary>
    private async Task PlayOnceAsync(byte[] pcm, WavAudio.WavFormat format, CancellationToken cancellationToken)
    {
        var durationMs = BytesToMilliseconds(pcm.Length, format.SampleRate, format.Channels);
        AutomatonDebug.LogInfo($"DirectorAudio.PlayOnceAsync: Entry - {durationMs}ms at {format.SampleRate}Hz, {format.Channels}ch");

        WarnIfInaudible();

        AudioTrack? track = null;
        CancellationTokenSource? linked = null;
        AudioFocusHold? focus = null;

        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_stateLock)
            {
                _playbackCts = linked;
            }

            var token = linked.Token;

            focus = AudioFocusHold.Acquire(_context);

            track = BuildTrack(format, pcm.Length);
            if (track == null)
            {
                PlaybackProblem?.Invoke("The device would not open an audio track for the reply.");
                return;
            }

            lock (_stateLock)
            {
                _track = track;
            }

            var playStartedAt = SystemClock.ElapsedRealtime();
            track.Play();

            var bytesPerFrame = Math.Max(1, format.Channels * (format.BitsPerSample / 8));
            var totalFrames = pcm.Length / bytesPerFrame;

            if (!WriteAll(track, pcm, token))
            {
                AutomatonDebug.LogWarning("DirectorAudio.PlayOnceAsync: Exit - writing was cut short");
                return;
            }

            // Write returns once the samples are queued, not once they are heard. The
            // track's own play head is the only honest answer to "is it finished", so
            // the wait is driven by that rather than by a guessed delay - guessing is
            // what used to cut every reply off after a fraction of a second.
            var outcome = await DrainAsync(track, totalFrames, durationMs, playStartedAt, token).ConfigureAwait(false);

            if (outcome == DrainOutcome.Stalled)
            {
                AutomatonDebug.LogError("DirectorAudio.PlayOnceAsync: Exit - the track never advanced");
                PlaybackProblem?.Invoke("The reply was sent to the speaker but nothing came out. Check the media volume and whether another app has the audio.");
                return;
            }

            AutomatonDebug.LogInfo($"DirectorAudio.PlayOnceAsync: Exit - drain finished as {outcome}");
        }
        catch (System.OperationCanceledException)
        {
            AutomatonDebug.LogInfo("DirectorAudio.PlayOnceAsync: cancelled");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.PlayOnceAsync: {ex.Message}");
            PlaybackProblem?.Invoke("The reply could not be played.");
        }
        finally
        {
            lock (_stateLock)
            {
                _track = null;
                if (ReferenceEquals(_playbackCts, linked))
                {
                    _playbackCts = null;
                }
            }

            ReleaseTrack(track);
            focus?.Release();
            linked?.Dispose();
        }
    }

    /// <summary>
    /// Builds the output track. Sized to a fraction of the clip on purpose: a buffer big
    /// enough for everything turns the blocking write into a memcpy and hides how far
    /// playback has actually got.
    /// </summary>
    private AudioTrack? BuildTrack(WavAudio.WavFormat format, int pcmBytes)
    {
        AutomatonDebug.Log($"DirectorAudio.BuildTrack: Entry - {format.SampleRate}Hz, {format.Channels}ch, pcmBytes={pcmBytes}");

        try
        {
            var channelMask = format.Channels >= 2 ? ChannelOut.Stereo : ChannelOut.Mono;

            var minBuffer = AudioTrack.GetMinBufferSize(format.SampleRate, channelMask, Android.Media.Encoding.Pcm16bit);
            if (minBuffer <= 0)
            {
                AutomatonDebug.LogError($"DirectorAudio.BuildTrack: Exit - device reported buffer size {minBuffer}");
                return null;
            }

            var wanted = BytesForMilliseconds(PlaybackBufferMs, format.SampleRate, format.Channels, format.BitsPerSample);
            var bufferBytes = Math.Max(minBuffer, wanted);

            // A clip shorter than the buffer would otherwise sit in a track that never
            // fills; the write still completes, and the drain still ends it correctly.
            bufferBytes = Math.Min(bufferBytes, Math.Max(minBuffer, pcmBytes));

            var track = new AudioTrack.Builder()
                .SetAudioAttributes(new AudioAttributes.Builder()!
                    .SetUsage(AudioUsageKind.Media)!
                    .SetContentType(AudioContentType.Speech)!
                    .Build()!)!
                .SetAudioFormat(new AudioFormat.Builder()!
                    .SetEncoding(Android.Media.Encoding.Pcm16bit)!
                    .SetSampleRate(format.SampleRate)!
                    .SetChannelMask(channelMask)!
                    .Build()!)!
                .SetBufferSizeInBytes(bufferBytes)!
                .SetTransferMode(AudioTrackMode.Stream)!
                .Build();

            if (track.State != AudioTrackState.Initialized)
            {
                AutomatonDebug.LogError($"DirectorAudio.BuildTrack: Exit - track state is {track.State}");
                ReleaseTrack(track);
                return null;
            }

            AutomatonDebug.Log($"DirectorAudio.BuildTrack: Exit - bufferBytes={bufferBytes} (minimum {minBuffer})");
            return track;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.BuildTrack: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Pushes the whole clip into the track. Each write blocks until the track has room,
    /// which is what paces this loop against real time. Returns false if it was stopped.
    /// </summary>
    private static bool WriteAll(AudioTrack track, byte[] pcm, CancellationToken cancellationToken)
    {
        var offset = 0;

        while (offset < pcm.Length)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            var written = track.Write(pcm, offset, pcm.Length - offset);
            if (written > 0)
            {
                offset += written;
                continue;
            }

            if (written == 0)
            {
                // Nothing accepted and no error: the track is paused or stopped under
                // us. Spinning here would burn a core for as long as that lasts.
                AutomatonDebug.LogWarning("DirectorAudio.WriteAll: track accepted nothing, stopping");
                return false;
            }

            AutomatonDebug.LogError($"DirectorAudio.WriteAll: write returned {written}");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Waits for the samples already queued to be heard.
    ///
    /// <c>Stop</c> on a streaming track means "play out what you have, then stop", so the
    /// track is stopped first and then watched: the play head keeps advancing through the
    /// tail. The deadline is the clip's own length plus slack, so a track that stalls
    /// cannot wedge the queue.
    /// </summary>
    private static async Task<DrainOutcome> DrainAsync(
        AudioTrack track,
        int totalFrames,
        int durationMs,
        long playStartedAt,
        CancellationToken cancellationToken)
    {
        var writesFinishedAt = SystemClock.ElapsedRealtime();
        var acceptedInMs = (int)(writesFinishedAt - playStartedAt);

        AutomatonDebug.Log($"DirectorAudio.DrainAsync: Entry - totalFrames={totalFrames}, durationMs={durationMs}, acceptedInMs={acceptedInMs}");

        try
        {
            track.Stop();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.DrainAsync: stop failed: {ex.Message}");
            return DrainOutcome.Failed;
        }

        // How long the writes took is itself evidence. Each one blocks until the track
        // has room, so a track that is really playing accepts the clip over roughly the
        // clip's own length. One that swallowed it instantly is connected to nothing.
        var swallowedInstantly = acceptedInMs < durationMs / 2;

        var deadline = playStartedAt + durationMs + DrainGraceMs;
        var head = 0;
        var furthest = 0;
        var headEverMoved = false;
        var lastProgressAt = writesFinishedAt;

        while (!cancellationToken.IsCancellationRequested)
        {
            head = track.PlaybackHeadPosition;
            var now = SystemClock.ElapsedRealtime();

            if (head > furthest)
            {
                furthest = head;
                headEverMoved = true;
                lastProgressAt = now;
            }

            if (headEverMoved)
            {
                if (head >= totalFrames)
                {
                    AutomatonDebug.Log($"DirectorAudio.DrainAsync: Exit - reached frame {head} of {totalFrames}");
                    return DrainOutcome.Completed;
                }

                if (now - lastProgressAt >= StallMs)
                {
                    AutomatonDebug.LogError($"DirectorAudio.DrainAsync: Exit - stalled at frame {head} of {totalFrames}");
                    return DrainOutcome.Stalled;
                }
            }
            else
            {
                if (swallowedInstantly && now - writesFinishedAt >= StallMs)
                {
                    // Never moved, and the clip went in far too fast to have been heard.
                    AutomatonDebug.LogError($"DirectorAudio.DrainAsync: Exit - the track accepted {durationMs}ms of audio in {acceptedInMs}ms and never advanced");
                    return DrainOutcome.Stalled;
                }

                // Not every device reports a usable play head - some audio back ends,
                // the emulator's included, leave it pinned at zero while playing
                // perfectly well. The write loop was paced by the track itself, so the
                // clock is a sound stand-in for the last bufferful.
                if (now - playStartedAt >= durationMs)
                {
                    AutomatonDebug.Log($"DirectorAudio.DrainAsync: Exit - no usable play head, finished on the clock after {now - playStartedAt}ms");
                    return DrainOutcome.Completed;
                }
            }

            if (now >= deadline)
            {
                AutomatonDebug.LogWarning($"DirectorAudio.DrainAsync: Exit - timed out at frame {head} of {totalFrames}");
                return DrainOutcome.TimedOut;
            }

            await Task.Delay(DrainPollMs, CancellationToken.None).ConfigureAwait(false);
        }

        AutomatonDebug.Log($"DirectorAudio.DrainAsync: Exit - cancelled at frame {head} of {totalFrames}");
        return DrainOutcome.Cancelled;
    }

    /// <summary>How a clip's playback ended.</summary>
    private enum DrainOutcome
    {
        /// <summary>Every sample was heard.</summary>
        Completed,

        /// <summary>The track stopped advancing: the samples went nowhere.</summary>
        Stalled,

        /// <summary>Still going when the clip's own length plus slack ran out.</summary>
        TimedOut,

        /// <summary>Cut off deliberately.</summary>
        Cancelled,

        /// <summary>The device refused to stop the track.</summary>
        Failed
    }

    /// <summary>
    /// The most common reason a reply is not heard has nothing to do with this code: the
    /// phone's media volume is down. Worth saying out loud rather than looking broken.
    /// </summary>
    private void WarnIfInaudible()
    {
        try
        {
            if (_context.GetSystemService(Context.AudioService) is not AudioManager manager)
            {
                AutomatonDebug.LogWarning("DirectorAudio.WarnIfInaudible: no audio manager");
                return;
            }

            var volume = manager.GetStreamVolume(Android.Media.Stream.Music);
            var maximum = manager.GetStreamMaxVolume(Android.Media.Stream.Music);
            AutomatonDebug.LogInfo($"DirectorAudio.WarnIfInaudible: media volume {volume}/{maximum}, mode={manager.Mode}");

            if (volume > 0)
            {
                return;
            }

            PlaybackProblem?.Invoke("The reply played, but this phone's media volume is at zero.");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.WarnIfInaudible: {ex.Message}");
        }
    }

    /// <summary>Cuts off whatever is playing, and drops anything queued behind it.</summary>
    public void StopPlayback()
    {
        AutomatonDebug.LogInfo("DirectorAudio.StopPlayback: Entry");

        AudioTrack? track;
        CancellationTokenSource? cts;

        lock (_stateLock)
        {
            track = _track;
            cts = _playbackCts;
            _playbackGeneration++;
        }

        // Cancelled first: the write loop and the drain both watch this, and pausing a
        // track they are still using is how a blocking write ends up stuck.
        try
        {
            cts?.Cancel();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.StopPlayback: cancel failed: {ex.Message}");
        }

        if (track == null)
        {
            AutomatonDebug.LogInfo("DirectorAudio.StopPlayback: Exit - nothing playing");
            return;
        }

        try
        {
            track.Pause();
            track.Flush();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.StopPlayback: {ex.Message}");
        }

        AutomatonDebug.LogInfo("DirectorAudio.StopPlayback: Exit");
    }

    private static void ReleaseTrack(AudioTrack? track)
    {
        if (track == null)
        {
            return;
        }

        try
        {
            track.Release();
            track.Dispose();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.ReleaseTrack: {ex.Message}");
        }
    }

    private static int MillisecondsToBytes(int milliseconds)
    {
        var bytesPerSecond = DirectorAudioFormats.SampleRate
            * DirectorAudioFormats.Channels
            * (DirectorAudioFormats.BitsPerSample / 8);
        return (int)(bytesPerSecond * (long)milliseconds / 1000);
    }

    private static int BytesForMilliseconds(int milliseconds, int sampleRate, int channels, int bitsPerSample)
    {
        var bytesPerSecond = sampleRate * channels * (bitsPerSample / 8);
        return (int)(bytesPerSecond * (long)milliseconds / 1000);
    }

    private static int BytesToMilliseconds(int bytes, int sampleRate = DirectorAudioFormats.SampleRate, int channels = DirectorAudioFormats.Channels)
    {
        var bytesPerSecond = sampleRate * channels * (DirectorAudioFormats.BitsPerSample / 8);
        if (bytesPerSecond <= 0)
        {
            return 0;
        }

        return (int)(bytes * 1000L / bytesPerSecond);
    }

    public void Dispose()
    {
        AutomatonDebug.LogInfo("DirectorAudio.Dispose: Entry");

        _ = StopCaptureAsync();
        StopPlayback();

        AutomatonDebug.LogInfo("DirectorAudio.Dispose: Exit");
    }

    /// <summary>
    /// Audio focus for the length of one reply.
    ///
    /// Without it the reply competes with whatever else is making noise, and on some
    /// devices loses. Requesting is best-effort: a refusal is logged and the clip is
    /// played anyway, because a quiet reply beats no reply.
    /// </summary>
    private sealed class AudioFocusHold
    {
        private readonly AudioManager _manager;
        private readonly AudioFocusRequestClass? _request;

        private AudioFocusHold(AudioManager manager, AudioFocusRequestClass? request)
        {
            _manager = manager;
            _request = request;
        }

        public static AudioFocusHold? Acquire(Context context)
        {
            AutomatonDebug.Log("DirectorAudio.AudioFocusHold.Acquire: Entry");

            if (context == null)
            {
                AutomatonDebug.LogError("DirectorAudio.AudioFocusHold.Acquire: context is null");
                return null;
            }

            try
            {
                if (context.GetSystemService(Context.AudioService) is not AudioManager manager)
                {
                    AutomatonDebug.LogWarning("DirectorAudio.AudioFocusHold.Acquire: Exit - no audio manager");
                    return null;
                }

                if (Build.VERSION.SdkInt < BuildVersionCodes.O)
                {
                    // The pre-Oreo call is the only one those devices have.
#pragma warning disable CA1422, CS0618
                    var legacy = manager.RequestAudioFocus(null, Android.Media.Stream.Music, AudioFocus.GainTransient);
#pragma warning restore CA1422, CS0618
                    AutomatonDebug.Log($"DirectorAudio.AudioFocusHold.Acquire: Exit - legacy request {legacy}");
                    return new AudioFocusHold(manager, null);
                }

                var request = new AudioFocusRequestClass.Builder(AudioFocus.GainTransientMayDuck)!
                    .SetAudioAttributes(new AudioAttributes.Builder()!
                        .SetUsage(AudioUsageKind.Media)!
                        .SetContentType(AudioContentType.Speech)!
                        .Build()!)!
                    .Build()!;

                var result = manager.RequestAudioFocus(request);
                AutomatonDebug.Log($"DirectorAudio.AudioFocusHold.Acquire: Exit - request {result}");
                return new AudioFocusHold(manager, request);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"DirectorAudio.AudioFocusHold.Acquire: {ex.Message}");
                return null;
            }
        }

        public void Release()
        {
            try
            {
                if (_request != null)
                {
                    _manager.AbandonAudioFocusRequest(_request);
                    return;
                }

#pragma warning disable CA1422, CS0618
                _manager.AbandonAudioFocus(null);
#pragma warning restore CA1422, CS0618
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"DirectorAudio.AudioFocusHold.Release: {ex.Message}");
            }
        }
    }
}
