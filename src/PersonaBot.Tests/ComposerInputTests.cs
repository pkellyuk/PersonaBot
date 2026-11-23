using Avalonia.Input;
using PersonaBot;
using Xunit;

public sealed class ComposerInputTests
{
    [Theory]
    [InlineData(false, Key.Enter, KeyModifiers.None, true)]
    [InlineData(true, Key.Enter, KeyModifiers.None, false)]
    [InlineData(true, Key.Enter, KeyModifiers.Shift, false)]
    [InlineData(true, Key.Enter, KeyModifiers.Control, true)]
    [InlineData(true, Key.S, KeyModifiers.Control, true)]
    [InlineData(false, Key.S, KeyModifiers.Control, false)]
    public void MultilineModeUsesAutomatonSendKeys(bool multiline, Key key, KeyModifiers modifiers, bool sends)
    {
        Assert.Equal(sends, ComposerInput.ShouldSend(multiline, key, modifiers));
    }

    [Theory]
    [InlineData("/", "Help", "")]
    [InlineData("/GOAL", "Goals", "")]
    [InlineData("/goal Verify checkout\nUse a guest account", "AchieveGoal", "Verify checkout\nUse a guest account")]
    [InlineData("/goal status", "GoalStatus", "")]
    [InlineData("/goal  pause", "PauseGoal", "")]
    [InlineData("/goal resume", "ResumeGoal", "")]
    [InlineData("/goal resume failed uploads", "AchieveGoal", "resume failed uploads")]
    [InlineData("/stop", "Stop", "")]
    [InlineData("/new", "New", "")]
    [InlineData("/clear", "Clear", "")]
    [InlineData("/other", "Unknown", "/other")]
    public void SlashCommandsParseLocally(string input, string command, string argument)
    {
        var parsed = ComposerCommands.Parse(input);
        Assert.True(parsed.HasValue);
        Assert.Equal(command, parsed.Value.Command.ToString());
        Assert.Equal(argument, parsed.Value.Argument);
    }

    [Fact]
    public void CompletionFiltersOnTheWholeCommandAndEscapingSendsLiteralText()
    {
        Assert.Equal(new[] { "/goal status" }, ComposerCommands.Suggest("/goal st").Select(entry => entry.Text));
        Assert.Contains(ComposerCommands.Suggest("/"), entry => entry.Text == "/clear");
        Assert.Empty(ComposerCommands.Suggest("/goal Inspect checkout"));
        Assert.Empty(ComposerCommands.Suggest("//clear"));
        Assert.Null(ComposerCommands.Parse("Explain /clear"));
        Assert.Null(ComposerCommands.Parse("  //clear"));
        Assert.Equal("  /clear", ComposerCommands.MessageText("  //clear"));
    }

    [Theory]
    [InlineData("restart the goal", true, false)]
    [InlineData("Can you please resume the stopped goal?", true, false)]
    [InlineData("Resume.", true, true)]
    [InlineData("continue it please", true, true)]
    [InlineData("continue testing on mobile", false, false)]
    [InlineData("what does resume the goal do?", false, false)]
    public void RecognisesChatRequestsToResumeAGoal(string input, bool expected, bool expectedBare)
    {
        Assert.Equal(expected, ComposerCommands.TryParseGoalResumeRequest(input, out var bare));
        Assert.Equal(expectedBare, bare);
    }
}
