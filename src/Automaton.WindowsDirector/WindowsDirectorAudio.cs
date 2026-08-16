using Automaton.Core.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Voice;
using NAudio.Wave;

namespace Automaton.WindowsDirector;

/// <summary>
/// The microphone and the speakers, for Windows.
///
/// The same job the Android Helper's <c>DirectorAudio</c> does, over NAudio instead of
/// <c>AudioRecord</c>/<c>AudioTrack</c>: capture a press as 16 kHz mono PCM16 wrapped in
/// a WAV, and play a reply back. The format is not a choice made here - it is
/// <see cref="DirectorAudioFormats"/>, which is what the host transcribes and renders.
///
/// One capture and one playback at a time, and never both: the wake recognizer and this
/// class both want the one input device, so <see cref="IsCapturing"/> is what the mic
/// owner rule in <c>DirectorGame</c> is built on.
/// </summary>
public sealed class WindowsDirectorAudio : IDirectorAudioPlayer, IDisposable
{
    /// <summary>Anything shorter than this is a mis-click, not speech.</summary>
    private const int MinimumClipMs = 250;

    /// <summary>
    /// A hard cap on one press. At 16 kHz mono PCM16 a minute is about 1.9 MB, and the
    /// frame is sent as a single WebSocket message - a stuck key should not grow without
    /// limit.
    /// </summary>
    private const int MaximumClipMs = 120000;

    /// <summary>
    /// How much audio NAudio accumulates before each callback. Short enough that the
    /// endpoint detector sees speech end promptly, long enough not to wake the thread
    /// pool constantly.
    /// </summary>
    private const int CaptureBufferMs = 50;

    /// <summary>
    /// Slack on top of a clip's own length before playback is given up on. Generous:
    /// being slow is normal, and cutting a reply short is the failure this path exists to
    /// avoid.
    /// </summary>
    private const int PlaybackGraceMs = 5000;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _playbackGate = new(1, 1);
    private readonly Func<int> _inputDeviceIndex;

    private WaveInEvent? _recorder;
    private MemoryStream? _captureBuffer;
    private VoiceUtteranceEndpointDetector? _endpointDetector;
    private Action<VoiceUtteranceEndReason>? _automaticEndpoint;
    private bool _endpointRaised;

    private WaveOutEvent? _output;

    /// <summary>
    /// Bumped by <see cref="StopPlayback"/>. A clip queued behind one that was cut off
    /// carries an older generation and drops itself rather than starting to speak after
    /// the user has already moved on.
    /// </summary>
    private int _playbackGeneration;

    private bool _disposed;

    /// <summary>
    /// Raised when a reply could not be heard and the reason is worth telling the user.
    /// Silence with no explanation is what makes this feature feel broken.
    /// </summary>
    public event Action<string>? PlaybackProblem;

    /// <summary>
    /// Raised when the microphone could not be opened or read. Same reasoning: a talk
    /// button that does nothing at all is worse than one that says why.
    /// </summary>
    public event Action<string>? CaptureProblem;

    /// <summary>
    /// <paramref name="inputDeviceIndex"/> is read at each capture rather than captured
    /// once, so changing the device in settings takes effect on the next press instead of
    /// on the next launch. A negative value follows the system default.
    /// </summary>
    public WindowsDirectorAudio(Func<int> inputDeviceIndex)
    {
        AutomatonDebug.LogInfo("WindowsDirectorAudio: Constructor entry");

        _inputDeviceIndex = inputDeviceIndex ?? throw new ArgumentNullException(nameof(inputDeviceIndex));

        AutomatonDebug.LogInfo("WindowsDirectorAudio: Constructor exit");
    }

    /// <summary>True between <see cref="StartCapture"/> and <see cref="StopCaptureAsync"/>.</summary>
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
    /// The recording devices Windows can see, as "index: name". Index -1 is the system
    /// default and is always offered first.
    /// </summary>
    public static IReadOnlyList<(int Index, string Name)> DescribeInputDevices()
    {
        AutomatonDebug.LogInfo("WindowsDirectorAudio.DescribeInputDevices: Entry");

        var devices = new List<(int, string)> { (WindowsDirectorSettings.SystemDefaultInputDevice, "System default") };

        try
        {
            for (var index = 0; index < WaveInEvent.DeviceCount; index++)
            {
                var capabilities = WaveInEvent.GetCapabilities(index);
                devices.Add((index, capabilities.ProductName));
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsDirectorAudio.DescribeInputDevices: {ex.GetType().Name}: {ex.Message}");
        }

        AutomatonDebug.LogInfo($"WindowsDirectorAudio.DescribeInputDevices: Exit - {devices.Count} entry(ies)");
        return devices;
    }

    /// <summary>
    /// Opens the microphone and starts accumulating. Returns false when the device
    /// refused, which on Windows is usually a missing microphone privacy permission or a
    /// device index that no longer exists.
    /// </summary>
    public bool StartCapture(
        VoiceUtteranceEndpointOptions? endpointOptions = null,
        Action<VoiceUtteranceEndReason>? automaticEndpoint = null)
    {
        AutomatonDebug.LogInfo("WindowsDirectorAudio.StartCapture: Entry");

        lock (_stateLock)
        {
            if (_disposed)
            {
                AutomatonDebug.LogWarning("WindowsDirectorAudio.StartCapture: Exit - disposed");
                return false;
            }

            if (_recorder != null)
            {
                AutomatonDebug.LogWarning("WindowsDirectorAudio.StartCapture: Exit - already capturing");
                return true;
            }
        }

        try
        {
            var deviceIndex = ResolveInputDevice();

            var recorder = new WaveInEvent
            {
                DeviceNumber = deviceIndex,
                WaveFormat = new WaveFormat(
                    DirectorAudioFormats.SampleRate,
                    DirectorAudioFormats.BitsPerSample,
                    DirectorAudioFormats.Channels),
                BufferMilliseconds = CaptureBufferMs
            };

            recorder.DataAvailable += OnDataAvailable;
            recorder.RecordingStopped += OnRecordingStopped;

            lock (_stateLock)
            {
                _recorder = recorder;
                _captureBuffer = new MemoryStream();
                _endpointDetector = automaticEndpoint == null ? null : new VoiceUtteranceEndpointDetector(endpointOptions);
                _automaticEndpoint = automaticEndpoint;
                _endpointRaised = false;
            }

            recorder.StartRecording();

            AutomatonDebug.LogInfo(
                $"WindowsDirectorAudio.StartCapture: Exit - recording from device {deviceIndex}, " +
                $"automaticEndpoint={automaticEndpoint != null}");
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsDirectorAudio.StartCapture: {ex.GetType().Name}: {ex.Message}");
            DiscardCapture();
            CaptureProblem?.Invoke($"The microphone could not be opened: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Stops the microphone and returns the press as a WAV, or null when there was
    /// nothing usable - too short, or never started.
    /// </summary>
    public async Task<byte[]?> StopCaptureAsync()
    {
        AutomatonDebug.LogInfo("WindowsDirectorAudio.StopCaptureAsync: Entry");

        WaveInEvent? recorder;
        MemoryStream? buffer;

        lock (_stateLock)
        {
            recorder = _recorder;
            buffer = _captureBuffer;
            _recorder = null;
            _captureBuffer = null;
            _endpointDetector = null;
            _automaticEndpoint = null;
        }

        if (recorder == null || buffer == null)
        {
            AutomatonDebug.LogWarning("WindowsDirectorAudio.StopCaptureAsync: Exit - was not capturing");
            return null;
        }

        try
        {
            recorder.StopRecording();

            // StopRecording is asynchronous: the final DataAvailable callbacks are still
            // in flight, and taking the buffer now would clip the end of the sentence.
            await Task.Delay(CaptureBufferMs * 2);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsDirectorAudio.StopCaptureAsync: stop failed: {ex.Message}");
        }
        finally
        {
            recorder.DataAvailable -= OnDataAvailable;
            recorder.RecordingStopped -= OnRecordingStopped;
            recorder.Dispose();
        }

        byte[] pcm;
        lock (_stateLock)
        {
            pcm = buffer.ToArray();
        }

        buffer.Dispose();

        var durationMs = PcmBytesToMilliseconds(pcm.Length);
        if (durationMs < MinimumClipMs)
        {
            AutomatonDebug.LogWarning($"WindowsDirectorAudio.StopCaptureAsync: Exit - only {durationMs}ms, discarding");
            return null;
        }

        var wav = WavAudio.WriteWav(
            pcm,
            DirectorAudioFormats.SampleRate,
            DirectorAudioFormats.Channels,
            DirectorAudioFormats.BitsPerSample);

        AutomatonDebug.LogInfo($"WindowsDirectorAudio.StopCaptureAsync: Exit - {durationMs}ms, {wav.Length} byte(s)");
        return wav;
    }

    /// <summary>Stops the microphone and throws the audio away.</summary>
    public Task CancelCaptureAsync()
    {
        AutomatonDebug.LogInfo("WindowsDirectorAudio.CancelCaptureAsync: Entry");

        DiscardCapture();

        AutomatonDebug.LogInfo("WindowsDirectorAudio.CancelCaptureAsync: Exit");
        return Task.CompletedTask;
    }

    /// <summary>How long the press so far has been, in milliseconds.</summary>
    public int CapturedMilliseconds
    {
        get
        {
            lock (_stateLock)
            {
                return _captureBuffer == null ? 0 : PcmBytesToMilliseconds((int)_captureBuffer.Length);
            }
        }
    }

    /// <summary>
    /// Plays a received WAV, start to finish. One clip at a time: two replies talking
    /// over each other is worse than one arriving late.
    /// </summary>
    public async Task PlayAsync(byte[] wav, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo($"WindowsDirectorAudio.PlayAsync: Entry - bytes={wav?.Length ?? -1}");

        if (wav == null || wav.Length == 0)
        {
            AutomatonDebug.LogWarning("WindowsDirectorAudio.PlayAsync: Exit - no audio");
            return;
        }

        if (_disposed)
        {
            AutomatonDebug.LogWarning("WindowsDirectorAudio.PlayAsync: Exit - disposed");
            return;
        }

        int generation;
        lock (_stateLock)
        {
            generation = _playbackGeneration;
        }

        await _playbackGate.WaitAsync(cancellationToken);
        try
        {
            lock (_stateLock)
            {
                if (generation != _playbackGeneration)
                {
                    AutomatonDebug.LogInfo("WindowsDirectorAudio.PlayAsync: Exit - superseded while queued");
                    return;
                }
            }

            await PlayOnceAsync(wav, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.LogInfo("WindowsDirectorAudio.PlayAsync: cancelled");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsDirectorAudio.PlayAsync: {ex.GetType().Name}: {ex.Message}");
            PlaybackProblem?.Invoke($"That reply could not be played: {ex.Message}");
        }
        finally
        {
            _playbackGate.Release();
        }

        AutomatonDebug.LogInfo("WindowsDirectorAudio.PlayAsync: Exit");
    }

    private async Task PlayOnceAsync(byte[] wav, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("WindowsDirectorAudio.PlayOnceAsync: Entry");

        using var source = new MemoryStream(wav);
        using var reader = new WaveFileReader(source);

        var expectedMs = (int)reader.TotalTime.TotalMilliseconds;
        if (expectedMs <= 0)
        {
            AutomatonDebug.LogWarning("WindowsDirectorAudio.PlayOnceAsync: Exit - the clip is empty");
            PlaybackProblem?.Invoke("That reply arrived with no audio in it.");
            return;
        }

        var finished = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new WaveOutEvent();

        void OnPlaybackStopped(object? sender, StoppedEventArgs stopped)
        {
            finished.TrySetResult(stopped.Exception);
        }

        output.PlaybackStopped += OnPlaybackStopped;

        try
        {
            output.Init(reader);

            lock (_stateLock)
            {
                _output = output;
            }

            output.Play();

            // The grace is on top of the clip's own length, because a device that stalls
            // must not hang the conversation for ever.
            var timeout = Task.Delay(expectedMs + PlaybackGraceMs, cancellationToken);
            var completed = await Task.WhenAny(finished.Task, timeout);

            if (completed != finished.Task)
            {
                AutomatonDebug.LogWarning($"WindowsDirectorAudio.PlayOnceAsync: gave up after {expectedMs + PlaybackGraceMs}ms");
                PlaybackProblem?.Invoke("That reply stopped part-way through.");
                return;
            }

            var failure = await finished.Task;
            if (failure != null)
            {
                AutomatonDebug.LogError($"WindowsDirectorAudio.PlayOnceAsync: {failure.GetType().Name}: {failure.Message}");
                PlaybackProblem?.Invoke($"That reply could not be played: {failure.Message}");
            }
        }
        finally
        {
            output.PlaybackStopped -= OnPlaybackStopped;

            lock (_stateLock)
            {
                if (ReferenceEquals(_output, output))
                {
                    _output = null;
                }
            }

            output.Dispose();
        }

        AutomatonDebug.Log("WindowsDirectorAudio.PlayOnceAsync: Exit");
    }

    /// <summary>
    /// Cuts off whatever is playing, and makes anything already queued drop itself.
    /// Called when the user starts talking: they have moved on.
    /// </summary>
    public void StopPlayback()
    {
        AutomatonDebug.LogInfo("WindowsDirectorAudio.StopPlayback: Entry");

        WaveOutEvent? output;
        lock (_stateLock)
        {
            _playbackGeneration++;
            output = _output;
        }

        try
        {
            output?.Stop();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"WindowsDirectorAudio.StopPlayback: {ex.Message}");
        }

        AutomatonDebug.LogInfo("WindowsDirectorAudio.StopPlayback: Exit");
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e == null || e.BytesRecorded <= 0)
        {
            return;
        }

        MemoryStream? buffer;
        VoiceUtteranceEndpointDetector? detector;
        Action<VoiceUtteranceEndReason>? automaticEndpoint;

        lock (_stateLock)
        {
            buffer = _captureBuffer;
            detector = _endpointDetector;
            automaticEndpoint = _automaticEndpoint;

            if (buffer == null)
            {
                return;
            }

            // NAudio reuses its buffer across callbacks, so this has to be copied inside
            // the lock rather than handed on.
            buffer.Write(e.Buffer, 0, e.BytesRecorded);

            if (PcmBytesToMilliseconds((int)buffer.Length) >= MaximumClipMs && !_endpointRaised)
            {
                _endpointRaised = true;
                AutomatonDebug.LogWarning("WindowsDirectorAudio.OnDataAvailable: the clip hit the maximum length");
                RaiseEndpointOffThread(automaticEndpoint, VoiceUtteranceEndReason.MaximumDuration);
                return;
            }

            if (detector == null || automaticEndpoint == null || _endpointRaised)
            {
                return;
            }
        }

        var reason = detector.ObservePcm16(e.Buffer, e.BytesRecorded, DirectorAudioFormats.SampleRate);
        if (reason == null)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_endpointRaised)
            {
                return;
            }

            _endpointRaised = true;
        }

        AutomatonDebug.LogInfo($"WindowsDirectorAudio.OnDataAvailable: automatic endpoint - {reason}");
        RaiseEndpointOffThread(automaticEndpoint, reason.Value);
    }

    /// <summary>
    /// The endpoint callback stops the recorder, and stopping a recorder from inside its
    /// own data callback deadlocks NAudio's worker.
    /// </summary>
    private static void RaiseEndpointOffThread(Action<VoiceUtteranceEndReason>? automaticEndpoint, VoiceUtteranceEndReason reason)
    {
        if (automaticEndpoint == null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                automaticEndpoint(reason);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"WindowsDirectorAudio.RaiseEndpointOffThread: {ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e?.Exception == null)
        {
            return;
        }

        AutomatonDebug.LogError($"WindowsDirectorAudio.OnRecordingStopped: {e.Exception.GetType().Name}: {e.Exception.Message}");
        CaptureProblem?.Invoke($"Recording stopped: {e.Exception.Message}");
    }

    private int ResolveInputDevice()
    {
        var configured = _inputDeviceIndex();
        if (configured < 0)
        {
            // NAudio's WAVE_MAPPER: whatever Windows currently calls the default.
            AutomatonDebug.Log("WindowsDirectorAudio.ResolveInputDevice: following the system default");
            return -1;
        }

        var deviceCount = WaveInEvent.DeviceCount;
        if (configured >= deviceCount)
        {
            AutomatonDebug.LogWarning(
                $"WindowsDirectorAudio.ResolveInputDevice: device {configured} is gone ({deviceCount} present), " +
                "falling back to the system default");
            return -1;
        }

        return configured;
    }

    private void DiscardCapture()
    {
        WaveInEvent? recorder;
        MemoryStream? buffer;

        lock (_stateLock)
        {
            recorder = _recorder;
            buffer = _captureBuffer;
            _recorder = null;
            _captureBuffer = null;
            _endpointDetector = null;
            _automaticEndpoint = null;
        }

        if (recorder != null)
        {
            try
            {
                recorder.StopRecording();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"WindowsDirectorAudio.DiscardCapture: {ex.Message}");
            }
            finally
            {
                recorder.DataAvailable -= OnDataAvailable;
                recorder.RecordingStopped -= OnRecordingStopped;
                recorder.Dispose();
            }
        }

        buffer?.Dispose();
    }

    private static int PcmBytesToMilliseconds(int bytes)
    {
        var bytesPerSecond = DirectorAudioFormats.SampleRate *
                             DirectorAudioFormats.Channels *
                             (DirectorAudioFormats.BitsPerSample / 8);

        return bytesPerSecond <= 0 ? 0 : (int)((long)bytes * 1000 / bytesPerSecond);
    }

    public void Dispose()
    {
        AutomatonDebug.LogInfo("WindowsDirectorAudio.Dispose: Entry");

        if (_disposed)
        {
            AutomatonDebug.LogInfo("WindowsDirectorAudio.Dispose: Exit - already disposed");
            return;
        }

        _disposed = true;

        StopPlayback();
        DiscardCapture();
        _playbackGate.Dispose();

        AutomatonDebug.LogInfo("WindowsDirectorAudio.Dispose: Exit");
    }
}
