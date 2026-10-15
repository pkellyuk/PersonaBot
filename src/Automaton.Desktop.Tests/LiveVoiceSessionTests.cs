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

    [Fact]
    public void AfterAnInterruption_TheModelIsToldWhatWasHeard_BeforeTheNewWords()
    {
        var message = LiveVoiceSession.WithInterruptionNote("Make it jazzy.", "Your library has twelve songs");

        Assert.Equal("[I interrupted you. I heard you say: \"Your library has twelve songs\" - I did not hear the rest.]\nMake it jazzy.", message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AnInterruptionBeforeAnyWords_AddsNoNote(string? heard)
    {
        Assert.Equal("Make it jazzy.", LiveVoiceSession.WithInterruptionNote("Make it jazzy.", heard));
    }

    [Theory]
    [InlineData("Stop listening.", false)]
    [InlineData("stop listening", false)]
    [InlineData("Automaton, stop listening!", false)]
    [InlineData("OK, stop listening please", false)]
    [InlineData("Start listening.", true)]
    [InlineData("start listening again", true)]
    [InlineData("Hey Automaton, start listening", true)]
    public void TheTwoCommands_AreRecognised(string said, bool startListening)
    {
        Assert.True(LiveVoiceSession.TryParseListeningCommand(said, out var start));
        Assert.Equal(startListening, start);
    }

    [Theory]
    [InlineData("I'll stop listening to that podcast")]
    [InlineData("Can you stop listening to the TV and start listening to me")]
    [InlineData("listening")]
    [InlineData("stop")]
    [InlineData("")]
    [InlineData(null)]
    public void AnythingElse_IsAnOrdinaryTurn(string? said)
    {
        Assert.False(LiveVoiceSession.TryParseListeningCommand(said, out _));
    }
}
