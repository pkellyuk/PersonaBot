using Automaton.Core.Voice;
using Xunit;
using Xunit.Abstractions;

namespace Automaton.Core.Tests.Voice;

/// <summary>
/// The vendored WebRTC module really cancels echo (LIVEVOICE.md §2.1): a speech-like signal is
/// "played", arrives at the "mic" 40 ms later and quieter, and must be strongly attenuated - while
/// a near-end voice talking over it survives.
/// </summary>
public sealed class WebRtcAudioProcessorTests
{
    private readonly ITestOutputHelper _output;

    public WebRtcAudioProcessorTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private const int Rate = 16000;
    private const int Frame = 160;

    [Fact]
    public void TheNativeModuleLoads()
    {
        Assert.True(WebRtcAudioProcessor.IsAvailable);
        using var apm = new WebRtcAudioProcessor();
        Assert.Equal(Frame, apm.CaptureFrameSamples);
        Assert.Equal(Frame, apm.RenderFrameSamples);
    }

    [Fact]
    public void Echo_IsCancelled_AndANearEndVoiceSurvives()
    {
        var seconds = 10;
        var total = Rate * seconds;
        var far = SpeechLikeNoise(total, seed: 7, amplitude: 0.25f);
        var delay = Rate * 40 / 1000;

        // The near end talks for the last 2 s: a 220 Hz tone with harmonics, like a voiced sound.
        var nearStart = Rate * 8;
        var near = new float[total];
        for (var i = nearStart; i < total; i++)
        {
            var t = i / (double)Rate;
            near[i] = (float)(0.08 * Math.Sin(2 * Math.PI * 220 * t) + 0.04 * Math.Sin(2 * Math.PI * 440 * t));
        }

        var mic = new float[total];
        var random = new Random(3);
        for (var i = 0; i < total; i++)
        {
            var echo = i >= delay ? 0.4f * far[i - delay] : 0f;
            mic[i] = echo + near[i] + (float)((random.NextDouble() - 0.5) * 0.002);
        }

        using var apm = new WebRtcAudioProcessor(options: new WebRtcProcessingOptions { NoiseSuppression = false });
        apm.StreamDelayMs = 40;
        var output = new float[total];
        var frame = new float[Frame];
        for (var start = 0; start + Frame <= total; start += Frame)
        {
            apm.ProcessRender(far.AsSpan(start, Frame));
            mic.AsSpan(start, Frame).CopyTo(frame);
            apm.ProcessCapture(frame);
            frame.CopyTo(output.AsSpan(start, Frame));
        }

        // Echo only, after 3 s to converge: at least 15 dB quieter than it arrived.
        var echoIn = Rms(mic, Rate * 4, Rate * 8);
        var echoOut = Rms(output, Rate * 4, Rate * 8);
        var erle = 20 * Math.Log10(echoIn / echoOut);
        _output.WriteLine($"echo in {Db(echoIn):0.0} dBFS, out {Db(echoOut):0.0} dBFS: reduced by {erle:0.0} dB");
        Assert.True(erle > 15, $"echo reduced by only {erle:0.0} dB ({Db(echoIn):0.0} -> {Db(echoOut):0.0} dBFS)");

        // Double talk: the near-end voice is still clearly there - far louder than the echo residue.
        var doubleTalkOut = Rms(output, Rate * 8 + Rate / 2, total);
        var nearAlone = Rms(near, Rate * 8 + Rate / 2, total);
        _output.WriteLine($"double talk: near end went in at {Db(nearAlone):0.0} dBFS, came out at {Db(doubleTalkOut):0.0} dBFS");
        Assert.True(doubleTalkOut > echoOut * 3, $"near end lost: {Db(doubleTalkOut):0.0} dBFS against echo residue {Db(echoOut):0.0}");
        Assert.True(doubleTalkOut > nearAlone * 0.3, $"near end attenuated too far: {Db(doubleTalkOut):0.0} dBFS, it went in at {Db(nearAlone):0.0}");
    }

    [Fact]
    public void AFrameOfTheWrongSize_IsRefused()
    {
        using var apm = new WebRtcAudioProcessor();
        Assert.Throws<ArgumentException>(() => apm.ProcessCapture(new float[100]));
        Assert.Throws<ArgumentException>(() => apm.ProcessRender(new float[320]));
    }

    [Fact]
    public void RatesItCannotProcess_AreRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebRtcAudioProcessor(captureSampleRate: 44100));
    }

    /// <summary>Noise shaped like speech: low-passed, and switched on and off in syllable-length bursts.</summary>
    private static float[] SpeechLikeNoise(int length, int seed, float amplitude)
    {
        var random = new Random(seed);
        var output = new float[length];
        double low = 0;
        for (var i = 0; i < length; i++)
        {
            low += 0.2 * ((random.NextDouble() * 2 - 1) - low);
            var syllable = Math.Sin(2 * Math.PI * 4 * i / (double)Rate);
            var envelope = syllable > -0.3 ? 1.0 : 0.05;
            output[i] = (float)(low * envelope * amplitude * 3);
        }

        return output;
    }

    private static double Rms(float[] data, int from, int to)
    {
        double sum = 0;
        for (var i = from; i < to; i++)
        {
            sum += data[i] * (double)data[i];
        }

        return Math.Sqrt(sum / Math.Max(1, to - from)) + 1e-12;
    }

    private static double Db(double rms) => 20 * Math.Log10(rms);
}
