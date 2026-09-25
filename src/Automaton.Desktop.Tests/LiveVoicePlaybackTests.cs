using Automaton.UI.Services.LiveVoice;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>Live voice's playback conversion (LIVEVOICE.md phase 5).</summary>
public sealed class LiveVoicePlaybackTests
{
    [Theory]
    [InlineData(1.5)]
    [InlineData(3.08)]
    [InlineData(20.0)]
    public void Speech_IsConvertedTo48kHz_AtAnyLength(double seconds)
    {
        // 3.08 s of 24 kHz speech overflowed an int capacity and threw in the first real test.
        var samples = (int)(24000 * seconds);
        var speech = Enumerable.Range(0, samples).Select(i => (float)Math.Sin(i * 0.1) * 0.3f).ToArray();

        var converted = DuplexAudio.ToPlaybackFormat(speech, 24000, 1);

        Assert.InRange(converted.Length, samples * 2 - 100, samples * 2 + 100);
    }

    [Fact]
    public void Stereo_IsMixedToMono()
    {
        var stereo = Enumerable.Range(0, 96000).Select(i => i % 2 == 0 ? 0.4f : 0.2f).ToArray();

        var converted = DuplexAudio.ToPlaybackFormat(stereo, 48000, 2);

        Assert.InRange(converted.Length, 47900, 48100);
        Assert.InRange(converted[24000], 0.29f, 0.31f);
    }
}
