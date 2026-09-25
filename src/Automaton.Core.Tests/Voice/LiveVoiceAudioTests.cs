using Automaton.Core.Models;
using Automaton.Core.Voice;
using Xunit;

namespace Automaton.Core.Tests.Voice;

/// <summary>Live voice's audio settings and helpers (LIVEVOICE.md §2.1, phase 2).</summary>
public sealed class LiveVoiceAudioTests
{
    [Theory]
    [InlineData("speakers", "auto", true, EchoCancellationMode.Windows)]
    [InlineData("speakers", "auto", false, EchoCancellationMode.WebRtc)]
    [InlineData("headset", "auto", true, EchoCancellationMode.Off)]
    [InlineData("headset", "windows", true, EchoCancellationMode.Windows)]
    [InlineData("speakers", "webrtc", true, EchoCancellationMode.WebRtc)]
    [InlineData("speakers", "off", true, EchoCancellationMode.Off)]
    [InlineData("speakers", "windows", false, EchoCancellationMode.WebRtc)]
    [InlineData("speakers", "nonsense", true, EchoCancellationMode.Windows)]
    public void TheEchoMode_FollowsTheSetupAndChoice(string setup, string choice, bool windowsAvailable, EchoCancellationMode expected)
    {
        var config = new LiveVoiceConfig { AudioSetup = setup, EchoCancellation = choice };

        Assert.Equal(expected, config.ResolveEchoCancellation(windowsAvailable));
    }

    [Fact]
    public void WindowsMode_WaitsOutTheFullWarmUp()
    {
        var config = new LiveVoiceConfig { WarmUpMs = 1500 };

        Assert.Equal(1500, config.ResolveWarmUpMs(EchoCancellationMode.Windows));
        Assert.Equal(500, config.ResolveWarmUpMs(EchoCancellationMode.WebRtc));
        Assert.Equal(5000, new LiveVoiceConfig { WarmUpMs = 99999 }.ResolveWarmUpMs(EchoCancellationMode.Windows));
    }

    [Fact]
    public void Config_DefaultsWhenMissing_AndRoundTrips()
    {
        var missing = System.Text.Json.JsonSerializer.Deserialize<AppConfig>("{}")!;
        Assert.Equal("speakers", missing.LiveVoice.AudioSetup);
        Assert.Equal("auto", missing.LiveVoice.EchoCancellation);

        var json = System.Text.Json.JsonSerializer.Serialize(new AppConfig { LiveVoice = new LiveVoiceConfig { AudioSetup = "headset", EchoCancellation = "webrtc", WarmUpMs = 900 } });
        var back = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(json)!;
        Assert.Contains("\"liveVoice\":", json);
        Assert.Equal(("headset", "webrtc", 900), (back.LiveVoice.AudioSetup, back.LiveVoice.EchoCancellation, back.LiveVoice.WarmUpMs));
    }

    [Fact]
    public void Frames_AreCutExactly_FromPacketsOfAnySize()
    {
        var frames = new List<float[]>();
        var accumulator = new FrameAccumulator(160);
        var next = 0f;
        foreach (var packet in new[] { 50, 97, 13, 400, 1, 159 })
        {
            var samples = new float[packet];
            for (var i = 0; i < packet; i++)
            {
                samples[i] = next++;
            }

            accumulator.Add(samples, frame => frames.Add((float[])frame.Clone()));
        }

        // 720 samples in: four full frames, 80 left waiting.
        Assert.Equal(4, frames.Count);
        Assert.All(frames, f => Assert.Equal(160, f.Length));
        Assert.Equal(Enumerable.Range(0, 640).Select(i => (float)i), frames.SelectMany(f => f));
    }

    [Fact]
    public void Pcm16_IsConvertedToFloats()
    {
        var frames = new List<float[]>();
        var accumulator = new FrameAccumulator(4);
        short[] values = [0, 16384, -16384, short.MinValue];
        var bytes = values.SelectMany(v => BitConverter.GetBytes(v)).ToArray();

        accumulator.AddPcm16(bytes, frame => frames.Add((float[])frame.Clone()));

        Assert.Equal(new[] { 0f, 0.5f, -0.5f, -1f }, Assert.Single(frames));
    }

    [Fact]
    public void Levels_AreInDbfs()
    {
        var fullScaleSine = Enumerable.Range(0, 1600).Select(i => (float)Math.Sin(2 * Math.PI * 100 * i / 16000.0)).ToArray();

        Assert.Equal(-3.0, AudioLevels.ToDbfs(AudioLevels.Rms(fullScaleSine)), 1);
        Assert.Equal(AudioLevels.Silence, AudioLevels.ToDbfs(AudioLevels.Rms(new float[160])));

        var quietThenLoud = new float[3200];
        fullScaleSine.AsSpan(0, 1600).CopyTo(quietThenLoud.AsSpan(1600));
        Assert.Equal(-3.0, AudioLevels.LoudestWindowDbfs(quietThenLoud, 1600), 1);
    }

    [Theory]
    [InlineData(-84, -83, true, "clean")]
    [InlineData(-62, -61, true, "clean")]
    [InlineData(-47, -40, false, "some echo")]
    [InlineData(-47, -30, false, "hears itself clearly")]
    public void TheEchoCheck_Verdict(double room, double loudest, bool clean, string wording)
    {
        var result = new EchoCheckResult { Mode = EchoCancellationMode.Windows, Ran = true, RoomDbfs = room, LoudestDbfs = loudest, DuringPlaybackDbfs = loudest - 3 };

        Assert.Equal(clean, result.IsClean);
        Assert.Contains(wording, result.Describe());
    }

    [Fact]
    public void AModeThatCouldNotRun_SaysWhy()
    {
        var result = new EchoCheckResult { Mode = EchoCancellationMode.Windows, Ran = false, Problem = "this microphone does not support it" };

        Assert.False(result.IsClean);
        Assert.Contains("not run - this microphone does not support it", result.Describe());
    }
}
