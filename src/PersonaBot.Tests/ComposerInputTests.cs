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
}
