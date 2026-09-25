using System.Runtime.InteropServices;
using Automaton.Core.Services;

namespace Automaton.Core.Voice;

/// <summary>What the WebRTC audio processing module does to the microphone, besides echo cancellation.</summary>
public sealed class WebRtcProcessingOptions
{
    public bool NoiseSuppression { get; init; } = true;

    /// <summary>0 low, 1 moderate, 2 high, 3 very high.</summary>
    public int NoiseSuppressionLevel { get; init; } = 1;

    public bool HighPassFilter { get; init; } = true;

    /// <summary>AGC2 (adaptive digital gain). Off by default: the VAD calibrates to the room itself.</summary>
    public bool AutomaticGain { get; init; }
}

/// <summary>
/// WebRTC's audio processing module (AEC3 echo cancellation, noise suppression, high-pass filter,
/// optional gain control) through the flat C API of the vendored <c>webrtc-apm.dll</c>
/// (Native/webrtc-apm/README.md). LIVEVOICE.md §2.1: the fallback when Windows' communications-mode
/// echo cancellation is unavailable or leaks.
///
/// Audio goes in 10 ms mono frames of floats in [-1, 1]. Every frame played to the speakers goes to
/// <see cref="ProcessRender"/> (the reference), and every frame from the mic goes through
/// <see cref="ProcessCapture"/>, which removes the echo of the reference in place. The two may be
/// called from different threads; the module is built for that (render and capture sides).
/// </summary>
public sealed class WebRtcAudioProcessor : IDisposable
{
    private const string Library = "webrtc-apm";

    private readonly IntPtr _apm;
    private readonly IntPtr _captureConfig;
    private readonly IntPtr _renderConfig;
    private readonly float[] _captureIn;
    private readonly float[] _captureOut;
    private readonly float[] _renderIn;
    private readonly float[] _renderOut;
    private readonly object _captureGate = new();
    private readonly object _renderGate = new();
    private bool _disposed;

    public WebRtcAudioProcessor(int captureSampleRate = 16000, int renderSampleRate = 16000, WebRtcProcessingOptions? options = null)
    {
        options ??= new WebRtcProcessingOptions();
        AutomatonDebug.Log($"WebRtcAudioProcessor: Entry - capture {captureSampleRate} Hz, render {renderSampleRate} Hz, ns={options.NoiseSuppression}/{options.NoiseSuppressionLevel}, hpf={options.HighPassFilter}, agc={options.AutomaticGain}");
        if (!IsSupportedRate(captureSampleRate))
        {
            throw new ArgumentOutOfRangeException(nameof(captureSampleRate), "WebRTC processes 8, 16, 32 or 48 kHz.");
        }

        if (!IsSupportedRate(renderSampleRate))
        {
            throw new ArgumentOutOfRangeException(nameof(renderSampleRate), "WebRTC processes 8, 16, 32 or 48 kHz.");
        }

        _apm = Native.webrtc_apm_create();
        if (_apm == IntPtr.Zero)
        {
            throw new InvalidOperationException("webrtc_apm_create failed.");
        }

        var config = Native.webrtc_apm_config_create();
        try
        {
            Native.webrtc_apm_config_set_echo_canceller(config, 1, 0);
            Native.webrtc_apm_config_set_noise_suppression(config, options.NoiseSuppression ? 1 : 0, Math.Clamp(options.NoiseSuppressionLevel, 0, 3));
            Native.webrtc_apm_config_set_high_pass_filter(config, options.HighPassFilter ? 1 : 0);
            Native.webrtc_apm_config_set_gain_controller2(config, options.AutomaticGain ? 1 : 0);
            Check(Native.webrtc_apm_apply_config(_apm, config), "apply_config");
        }
        finally
        {
            Native.webrtc_apm_config_destroy(config);
        }

        Check(Native.webrtc_apm_initialize(_apm), "initialize");

        _captureConfig = Native.webrtc_apm_stream_config_create(captureSampleRate, 1);
        _renderConfig = Native.webrtc_apm_stream_config_create(renderSampleRate, 1);
        CaptureFrameSamples = (int)Native.webrtc_apm_get_frame_size(captureSampleRate);
        RenderFrameSamples = (int)Native.webrtc_apm_get_frame_size(renderSampleRate);
        _captureIn = new float[CaptureFrameSamples];
        _captureOut = new float[CaptureFrameSamples];
        _renderIn = new float[RenderFrameSamples];
        _renderOut = new float[RenderFrameSamples];
        CaptureSampleRate = captureSampleRate;
        RenderSampleRate = renderSampleRate;
        AutomatonDebug.Log($"WebRtcAudioProcessor: Exit - frames of {CaptureFrameSamples} (capture) and {RenderFrameSamples} (render) samples");
    }

    public int CaptureSampleRate { get; }
    public int RenderSampleRate { get; }

    /// <summary>Samples in one 10 ms capture frame (160 at 16 kHz).</summary>
    public int CaptureFrameSamples { get; }

    /// <summary>Samples in one 10 ms render frame.</summary>
    public int RenderFrameSamples { get; }

    /// <summary>
    /// Whether the native library can be loaded on this machine. Checked once; false on a platform
    /// without the vendored DLL, where callers fall back to no echo cancellation.
    /// </summary>
    public static bool IsAvailable => Availability.Value;

    private static readonly Lazy<bool> Availability = new(() =>
    {
        try
        {
            var probe = Native.webrtc_apm_get_frame_size(16000);
            AutomatonDebug.Log($"WebRtcAudioProcessor.IsAvailable: loaded ({probe} samples per 16 kHz frame)");
            return probe > 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            AutomatonDebug.LogWarning($"WebRtcAudioProcessor.IsAvailable: not available - {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    });

    /// <summary>
    /// The delay between a frame going to <see cref="ProcessRender"/> and its echo reaching
    /// <see cref="ProcessCapture"/>: output buffering plus input buffering. AEC3 estimates the true
    /// delay itself; this is the starting point.
    /// </summary>
    public int StreamDelayMs
    {
        set
        {
            ThrowIfDisposed();
            Native.webrtc_apm_set_stream_delay_ms(_apm, Math.Clamp(value, 0, 500));
        }
    }

    /// <summary>One 10 ms frame of what is being played to the speakers.</summary>
    public void ProcessRender(ReadOnlySpan<float> frame)
    {
        ThrowIfDisposed();
        if (frame.Length != RenderFrameSamples)
        {
            throw new ArgumentException($"A render frame is {RenderFrameSamples} samples, not {frame.Length}.", nameof(frame));
        }

        lock (_renderGate)
        {
            frame.CopyTo(_renderIn);
            Run(_renderIn, _renderOut, (src, dest) => Native.webrtc_apm_process_reverse_stream(_apm, src, _renderConfig, _renderConfig, dest), "process_reverse_stream");
        }
    }

    /// <summary>One 10 ms frame from the microphone, with the echo removed in place.</summary>
    public void ProcessCapture(Span<float> frame)
    {
        ThrowIfDisposed();
        if (frame.Length != CaptureFrameSamples)
        {
            throw new ArgumentException($"A capture frame is {CaptureFrameSamples} samples, not {frame.Length}.", nameof(frame));
        }

        lock (_captureGate)
        {
            frame.CopyTo(_captureIn);
            Run(_captureIn, _captureOut, (src, dest) => Native.webrtc_apm_process_stream(_apm, src, _captureConfig, _captureConfig, dest), "process_stream");
            _captureOut.AsSpan().CopyTo(frame);
        }
    }

    /// <summary>
    /// Calls one of the processing functions with the <c>const float* const*</c> channel-pointer
    /// arrays it takes: a one-element array holding the address of the pinned mono buffer.
    /// </summary>
    private static void Run(float[] input, float[] output, Func<IntPtr[], IntPtr[], int> call, string what)
    {
        var inHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        var outHandle = GCHandle.Alloc(output, GCHandleType.Pinned);
        try
        {
            var result = call([inHandle.AddrOfPinnedObject()], [outHandle.AddrOfPinnedObject()]);
            Check(result, what);
        }
        finally
        {
            inHandle.Free();
            outHandle.Free();
        }
    }

    private static bool IsSupportedRate(int rate) => rate is 8000 or 16000 or 32000 or 48000;

    private static void Check(int result, string what)
    {
        if (result != 0)
        {
            throw new InvalidOperationException($"webrtc_apm_{what} failed with {result}.");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Native.webrtc_apm_stream_config_destroy(_captureConfig);
        Native.webrtc_apm_stream_config_destroy(_renderConfig);
        Native.webrtc_apm_destroy(_apm);
        AutomatonDebug.Log("WebRtcAudioProcessor.Dispose: released");
    }

    /// <summary>The flat C API in audio_processing.h (LSXPrime/webrtc-audio-processing).</summary>
    private static class Native
    {
        [DllImport(Library)] public static extern IntPtr webrtc_apm_create();
        [DllImport(Library)] public static extern void webrtc_apm_destroy(IntPtr apm);
        [DllImport(Library)] public static extern IntPtr webrtc_apm_config_create();
        [DllImport(Library)] public static extern void webrtc_apm_config_destroy(IntPtr config);
        [DllImport(Library)] public static extern void webrtc_apm_config_set_echo_canceller(IntPtr config, int enabled, int mobileMode);
        [DllImport(Library)] public static extern void webrtc_apm_config_set_noise_suppression(IntPtr config, int enabled, int level);
        [DllImport(Library)] public static extern void webrtc_apm_config_set_high_pass_filter(IntPtr config, int enabled);
        [DllImport(Library)] public static extern void webrtc_apm_config_set_gain_controller2(IntPtr config, int enabled);
        [DllImport(Library)] public static extern int webrtc_apm_apply_config(IntPtr apm, IntPtr config);
        [DllImport(Library)] public static extern int webrtc_apm_initialize(IntPtr apm);
        [DllImport(Library)] public static extern IntPtr webrtc_apm_stream_config_create(int sampleRateHz, nuint numChannels);
        [DllImport(Library)] public static extern void webrtc_apm_stream_config_destroy(IntPtr config);
        [DllImport(Library)] public static extern nuint webrtc_apm_get_frame_size(int sampleRateHz);
        [DllImport(Library)] public static extern void webrtc_apm_set_stream_delay_ms(IntPtr apm, int delay);

        [DllImport(Library)]
        public static extern int webrtc_apm_process_stream(IntPtr apm, IntPtr[] src, IntPtr inputConfig, IntPtr outputConfig, IntPtr[] dest);

        [DllImport(Library)]
        public static extern int webrtc_apm_process_reverse_stream(IntPtr apm, IntPtr[] src, IntPtr inputConfig, IntPtr outputConfig, IntPtr[] dest);
    }
}
