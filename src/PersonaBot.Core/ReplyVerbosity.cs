using Automaton.Core.Models;

namespace PersonaBot;

public static class ReplyVerbosity
{
    public const string Human = "human";

    public static IReadOnlyList<string> Options { get; } =
        [Human, ResponseVerbosity.Terse, ResponseVerbosity.Normal, ResponseVerbosity.Verbose];

    /// <summary>An option as the person reads it. The options themselves stay English: they are saved and sent to the phone.</summary>
    public static string Label(string option) => Display(option) switch
    {
        ResponseVerbosity.Terse => Loc.TextFor("reply length", "terse"),
        ResponseVerbosity.Normal => Loc.TextFor("reply length", "normal"),
        ResponseVerbosity.Verbose => Loc.TextFor("reply length", "verbose"),
        _ => Loc.TextFor("reply length", "human")
    };

    public static string Display(string? value) =>
        Options.FirstOrDefault(option => string.Equals(option, value?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Human;
}
