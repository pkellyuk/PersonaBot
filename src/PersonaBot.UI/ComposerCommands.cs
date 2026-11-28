namespace PersonaBot;

internal enum ComposerCommand { Help, Goals, AchieveGoal, GoalStatus, PauseGoal, ResumeGoal, Stop, New, Clear, Unknown }

internal static partial class ComposerCommands
{
    internal sealed record Entry(string Text, string Description, ComposerCommand Command);

    public static IReadOnlyList<Entry> Entries { get; } =
    [
        new("/goal", Loc.Mark("Open this chat’s Goals board"), ComposerCommand.Goals),
        new("/goal <outcome>", Loc.Mark("Start working toward a saved goal"), ComposerCommand.AchieveGoal),
        new("/goal status", Loc.Mark("Show progress on a goal"), ComposerCommand.GoalStatus),
        new("/goal pause", Loc.Mark("Pause the running goal"), ComposerCommand.PauseGoal),
        new("/goal resume", Loc.Mark("Resume a goal from saved progress"), ComposerCommand.ResumeGoal),
        new("/stop", Loc.Mark("Stop the current run"), ComposerCommand.Stop),
        new("/new", Loc.Mark("Start a chat with this persona"), ComposerCommand.New),
        new("/clear", Loc.Mark("Confirm before clearing this chat’s history"), ComposerCommand.Clear),
        new("/help", Loc.Mark("Show all slash commands"), ComposerCommand.Help)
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

    // Keep conversational routing narrow so ordinary instructions such as "continue testing on mobile" still reach the model.
    [System.Text.RegularExpressions.GeneratedRegex(
        @"^(?:(?:can|could|would) you\s+)?(?:please\s+)?(?:(?<bare>resume|continue)(?:\s+it)?|(?:resume|continue|restart)\s+(?:(?:the|my|this)\s+)?(?:(?:current|stopped|paused)\s+)?goal)(?:\s+please)?[.!?]*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ResumePattern();

    public static bool TryParseGoalResumeRequest(string? text, out bool bare)
    {
        var match = ResumePattern().Match(text?.Trim() ?? "");
        bare = match.Groups["bare"].Success;
        return match.Success;
    }
}
