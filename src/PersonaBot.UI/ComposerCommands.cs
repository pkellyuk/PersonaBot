namespace PersonaBot;

internal enum ComposerCommand { Help, Goals, AchieveGoal, GoalStatus, PauseGoal, ResumeGoal, Stop, New, Clear, Unknown }

internal static class ComposerCommands
{
    internal sealed record Entry(string Text, string Description, ComposerCommand Command);

    public static IReadOnlyList<Entry> Entries { get; } =
    [
        new("/goal", "Open this chat’s Goals board", ComposerCommand.Goals),
        new("/goal <outcome>", "Start working toward a saved goal", ComposerCommand.AchieveGoal),
        new("/goal status", "Show progress on a goal", ComposerCommand.GoalStatus),
        new("/goal pause", "Pause the running goal", ComposerCommand.PauseGoal),
        new("/goal resume", "Resume a goal from saved progress", ComposerCommand.ResumeGoal),
        new("/stop", "Stop the current run", ComposerCommand.Stop),
        new("/new", "Start a chat with this persona", ComposerCommand.New),
        new("/clear", "Confirm before clearing this chat’s history", ComposerCommand.Clear),
        new("/help", "Show all slash commands", ComposerCommand.Help)
    ];

    public static IReadOnlyList<Entry> Suggest(string? text)
    {
        var input = text?.TrimStart();
        if (input == null || !input.StartsWith('/') || input.StartsWith("//", StringComparison.Ordinal)) return [];
        return Entries.Where(entry => entry.Text.StartsWith(input, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public static (ComposerCommand Command, string Argument)? Parse(string? text)
    {
        var input = text?.Trim();
        if (input == null || !input.StartsWith('/') || input.StartsWith("//", StringComparison.Ordinal)) return null;
        if (input == "/") return (ComposerCommand.Help, "");

        var entry = Entries.FirstOrDefault(candidate => candidate.Command != ComposerCommand.AchieveGoal &&
            candidate.Text.Equals(input, StringComparison.OrdinalIgnoreCase));
        if (entry != null) return (entry.Command, "");
        if (input.Length > 5 && input.StartsWith("/goal", StringComparison.OrdinalIgnoreCase) && char.IsWhiteSpace(input[5]))
        {
            var argument = input[6..].TrimStart();
            var subcommand = Entries.FirstOrDefault(candidate =>
                candidate.Command is ComposerCommand.GoalStatus or ComposerCommand.PauseGoal or ComposerCommand.ResumeGoal &&
                candidate.Text.AsSpan(6).Equals(argument.AsSpan(), StringComparison.OrdinalIgnoreCase));
            return subcommand != null ? (subcommand.Command, "") : (ComposerCommand.AchieveGoal, argument);
        }
        return (ComposerCommand.Unknown, input);
    }

    public static string? MessageText(string? text)
    {
        var input = text?.TrimStart();
        if (input == null || !input.StartsWith("//", StringComparison.Ordinal)) return text;
        return text!.Remove(text.Length - input.Length, 1);
    }
}
