using Automaton.UI.Services.LiveVoice;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>Live voice barge-in rules (LIVEVOICE.md §4).</summary>
public sealed class LiveVoiceSessionTests
{
    [Theory]
    [InlineData("stop", true)]
    [InlineData("Make it jazzy", true)]
    [InlineData("wait, no", true)]
    [InlineData("Mm-hmm.", false)]
    [InlineData("yeah", false)]
    [InlineData("okay, right", false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    public void OnlyARealWordInterrupts(string partial, bool interrupts)
    {
        Assert.Equal(interrupts, LiveVoiceSession.IsRealInterruption(partial));
    }
}
