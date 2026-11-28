namespace PersonaBot;

public sealed record PersonaTheme(string Id, string Name, string Symbol, string Accent, string Page, string Card, string Ink, string Muted, bool Light = false);

/// <summary>The appearance palettes shared by PersonaBot's desktop and phone apps.</summary>
public static class PersonaThemes
{
    public static IReadOnlyList<PersonaTheme> All { get; } =
    [
        new("default", Loc.Mark("Default"), "✦", "#76DCC6", "#101827", "#192438", "#E8EEF8", "#9EAFC7"),
        new("robots", Loc.Mark("Robots"), "🤖", "#61D9EF", "#101C29", "#1B3042", "#E7F8FF", "#98BACA"),
        new("dinosaurs", Loc.Mark("Dinosaurs"), "🦖", "#9FE1A0", "#14221C", "#233A2E", "#EFF8E9", "#ACC1A7"),
        new("aquarium", Loc.Mark("Aquarium"), "🐠", "#67DDFA", "#0C1D2C", "#14364A", "#E0F8FF", "#96BECE"),
        new("hell", Loc.Mark("Hell"), "🔥", "#FFAB79", "#27191C", "#42262B", "#FFF1E7", "#D3ADA3"),
        new("heaven", Loc.Mark("Heaven"), "☁", "#547EC0", "#EAF2FC", "#FBFDFF", "#183258", "#596F90", true),
        new("dark", Loc.Mark("Dark"), "◐", "#B7C5DE", "#101114", "#1C1E24", "#EDEFF5", "#A1A7B3"),
        new("light", Loc.Mark("Light"), "☀", "#367D95", "#EFF2F6", "#FFFFFF", "#182536", "#5B6A7C", true),
        new("grape", Loc.Mark("Grape"), "🍇", "#D0AEFF", "#201A2E", "#332843", "#F4EBFF", "#BBACCF")
    ];

    public static PersonaTheme Get(string? id) => All.FirstOrDefault(theme => theme.Id == id) ?? All[0];
}
