using Automaton.Core.Models;

namespace PersonaBot;

public static class ReplyVerbosity
{
    public const string Human = "human";

    public static IReadOnlyList<string> Options { get; } =
        [Human, ResponseVerbosity.Terse, ResponseVerbosity.Normal, ResponseVerbosity.Verbose];

    public static string Display(string? value) =>
        Options.FirstOrDefault(option => string.Equals(option, value?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Human;
}
