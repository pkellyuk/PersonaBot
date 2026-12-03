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

    internal static string InstructionFor(string mode)
    {
        var guidance = ResponseVerbosity.InstructionFor(mode) ?? (mode == Human
            ? "[Reply length: human] Write the chat reply according to the user's request. PersonaBot handles any spoken summary separately."
            : "[Reply length: normal] Use your usual reply length and follow any length the user asks for.");
        return guidance + "\nPersonaBot sets this mode for the current request. If asked which mode is active, use this value. " +
            "Messages in the transcript may describe earlier settings.";
    }
}
