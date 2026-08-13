using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.Media;
using Automaton.Core.Models;
using Automaton.Core.Services;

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
public sealed class DirectorAudio : IDisposable
{
    /// <summary>Anything shorter than this is a mis-tap, not speech.</summary>
    private const int MinimumClipMs = 250;

    /// <summary>
    /// A hard cap on one press. At 16 kHz mono PCM16 a minute is about 1.9 MB, and the
    /// frame is sent as a single WebSocket message - a pocket-pressed button should not
    /// grow without limit.
    /// </summary>
    private const int MaximumClipMs = 120000;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _playbackGate = new(1, 1);

    private AudioRecord? _recorder;
    private MemoryStream? _captureBuffer;
    private Task? _captureTask;
    private CancellationTokenSource? _captureCts;
    private AudioTrack? _track;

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
    public bool StartCapture()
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
            _captureTask = Task.Run(() => CaptureLoop(recorder, buffer, bufferBytes, cts.Token));

            AutomatonDebug.LogInfo($"DirectorAudio.StartCapture: Exit - capturing, bufferBytes={bufferBytes}");
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.StartCapture: failed: {ex.Message}");
            return false;
        }
    }

    private void CaptureLoop(AudioRecord recorder, MemoryStream buffer, int bufferBytes, CancellationToken cancellationToken)
    {
        AutomatonDebug.LogInfo("DirectorAudio.CaptureLoop: Entry");

        var maximumBytes = MillisecondsToBytes(MaximumClipMs);
        var chunk = new byte[bufferBytes];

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
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.CaptureLoop: {ex.Message}");
        }

        AutomatonDebug.LogInfo($"DirectorAudio.CaptureLoop: Exit - capturedBytes={buffer.Length}");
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
    /// Plays a received WAV. Utterances queue rather than overlap - two replies talking
    /// over each other is worse than waiting for the first to finish.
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
            return;
        }

        if (format.BitsPerSample != 16)
        {
            AutomatonDebug.LogError($"DirectorAudio.PlayAsync: Exit - {format.BitsPerSample}-bit audio is not supported");
            return;
        }

        await _playbackGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        AudioTrack? track = null;

        try
        {
            var channelMask = format.Channels >= 2 ? ChannelOut.Stereo : ChannelOut.Mono;
            var minBuffer = AudioTrack.GetMinBufferSize(format.SampleRate, channelMask, Android.Media.Encoding.Pcm16bit);
            var bufferBytes = Math.Max(minBuffer, pcm.Length);

            track = new AudioTrack.Builder()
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

            lock (_stateLock)
            {
                _track = track;
            }

            track.Play();

            var offset = 0;
            while (offset < pcm.Length && !cancellationToken.IsCancellationRequested)
            {
                var written = track.Write(pcm, offset, pcm.Length - offset);
                if (written <= 0)
                {
                    AutomatonDebug.LogError($"DirectorAudio.PlayAsync: write returned {written}");
                    break;
                }

                offset += written;
            }

            // Write returns once the data is queued, not once it is heard. Without this
            // the track is released mid-sentence and the tail is cut off.
            if (!cancellationToken.IsCancellationRequested)
            {
                var remainingMs = BytesToMilliseconds(pcm.Length, format.SampleRate, format.Channels);
                track.Stop();
                await Task.Delay(Math.Min(remainingMs, 500), CancellationToken.None).ConfigureAwait(false);
            }

            AutomatonDebug.LogInfo($"DirectorAudio.PlayAsync: Exit - played {format.DurationMs}ms at {format.SampleRate}Hz");
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.LogInfo("DirectorAudio.PlayAsync: cancelled");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorAudio.PlayAsync: {ex.Message}");
        }
        finally
        {
            lock (_stateLock)
            {
                _track = null;
            }

            try
            {
                track?.Release();
                track?.Dispose();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"DirectorAudio.PlayAsync: release failed: {ex.Message}");
            }

            _playbackGate.Release();
        }
    }

    /// <summary>Cuts off whatever is playing.</summary>
    public void StopPlayback()
    {
        AutomatonDebug.LogInfo("DirectorAudio.StopPlayback: Entry");

        AudioTrack? track;
        lock (_stateLock)
        {
            track = _track;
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

    private static int MillisecondsToBytes(int milliseconds)
    {
        var bytesPerSecond = DirectorAudioFormats.SampleRate
            * DirectorAudioFormats.Channels
            * (DirectorAudioFormats.BitsPerSample / 8);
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
}
