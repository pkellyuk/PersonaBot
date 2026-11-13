using Avalonia.Input;

namespace PersonaBot;

public static class ComposerInput
{
    public static bool ShouldSend(bool multiline, Key key, KeyModifiers modifiers) =>
        key == Key.Enter && (!multiline || modifiers == KeyModifiers.Control)
        || multiline && key == Key.S && modifiers.HasFlag(KeyModifiers.Control);
}
