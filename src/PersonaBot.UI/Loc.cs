using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;

namespace PersonaBot;

/// <summary>VRX-style resource lookup: English fallback, culture-aware placeholders, and a pseudo locale for layout checks.</summary>
public static class Loc
{
    public sealed record LanguageChoice(string Id, string Name) { public override string ToString() => Name; }
    public static IReadOnlyList<LanguageChoice> Languages { get; } =
    [new("system", "System / Windows"), new("en", "English"), new("de", "Deutsch"), new("es", "Español"), new("fr", "Français"), new("pseudo", "[Pseudo · layout testing]")];
    private static readonly ResourceManager Resources = new("PersonaBot.Strings", typeof(Loc).Assembly) { IgnoreCase = true };
    private static CultureInfo _culture = CultureInfo.CurrentUICulture;
    private static bool _pseudo;
    private static readonly Regex Placeholders = new(@"\{\{|\}\}|\{\d+(?:,-?\d+)?(?::[^{}]*)?\}", RegexOptions.CultureInvariant);

    public static void Configure(string? language)
    {
        _pseudo = language == "pseudo";
        _culture = language is null or "system" or "pseudo" ? CultureInfo.InstalledUICulture
            : CultureInfo.GetCultureInfo(Languages.Any(l => l.Id == language) ? language : "en");
        // Do not change CurrentCulture: guest commands and network protocols retain their original numeric syntax.
    }

    public static string Text(string english)
    {
        if (string.IsNullOrEmpty(english)) return english;
        if (_pseudo && english.StartsWith('[') && english.EndsWith(']')) return english;
        var translated = Resources.GetString(english, _culture) ?? english;
        return _pseudo ? Pseudo(translated) : translated;
    }

    public static string Format(string english, params object?[] arguments) => string.Format(_culture, Text(english), arguments);

    internal static string Pseudo(string value)
    {
        var result = new System.Text.StringBuilder("[");
        var at = 0;
        foreach (Match match in Placeholders.Matches(value))
        {
            result.Append(Accent(value[at..match.Index])).Append(match.Value);
            at = match.Index + match.Length;
        }
        result.Append(Accent(value[at..])).Append(' ').Append('·', Math.Max(2, value.Length / 3)).Append(']');
        return result.ToString();
    }

    private static string Accent(string value) => new(value.Select(c => c switch
    { 'a' => 'á', 'e' => 'é', 'i' => 'í', 'o' => 'ó', 'u' => 'ú', 'A' => 'Á', 'E' => 'É', _ => c }).ToArray());
}
