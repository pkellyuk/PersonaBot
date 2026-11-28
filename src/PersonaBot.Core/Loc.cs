using System.Diagnostics;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;

namespace PersonaBot;

/// <summary>
/// PersonaBot's translations. The English text is the key: <c>Loc.Text("Save")</c> returns the text for the chosen
/// language, or "Save" itself when that language has no translation. Strings.resx lists every key (LocalisationTests
/// keeps it in step with the source) and Strings.[language].resx translate them. Text for the AI model, logs, shell
/// commands and file names is never passed through here. There is also a pseudo locale for layout checks.
/// </summary>
public static class Loc
{
    public sealed record LanguageChoice(string Id, string Name) { public override string ToString() => Name; }

    /// <summary>The languages PersonaBot is translated into, each named in its own language. English is the source.</summary>
    public static IReadOnlyList<LanguageChoice> Translations { get; } =
    [
        new("en", "English"), new("fr", "Français"), new("de", "Deutsch"), new("es", "Español"), new("it", "Italiano"),
        new("pt", "Português"), new("zh-Hans", "简体中文"), new("ja", "日本語"), new("ko", "한국어")
    ];

    /// <summary>What Settings offers: the device's own language, each translation, and the pseudo locale.</summary>
    public static IReadOnlyList<LanguageChoice> Languages =>
        [new("system", Loc.Text("Same as this device")), .. Translations, new("pseudo", "[Pseudo · layout testing]")];

    private static readonly ResourceManager Resources = new("PersonaBot.Strings", typeof(Loc).Assembly) { IgnoreCase = false };
    private static readonly Regex Placeholders = new(@"\{\{|\}\}|\{\d+(?:,-?\d+)?(?::[^{}]*)?\}", RegexOptions.CultureInvariant);
    // Read before Configure changes the UI culture, so "system" always means what the device reported at startup.
    private static CultureInfo _system = CultureInfo.CurrentUICulture;
    private static CultureInfo _culture = Supported(CultureInfo.CurrentUICulture);
    private static bool _pseudo;
    private static bool _systemIsPseudo;

    /// <summary>The culture of the text on show: use it for dates and numbers written beside translated text.</summary>
    public static CultureInfo Culture => _culture;

    /// <summary>The translation in use ("en", "fr", "zh-Hans"…): the id from <see cref="Translations"/>.</summary>
    public static string Language
    {
        get
        {
            for (var culture = _culture; !string.IsNullOrEmpty(culture.Name); culture = culture.Parent)
            {
                if (Translations.Any(t => t.Id == culture.Name)) return culture.Name;
            }
            return "en";
        }
    }

    /// <summary>
    /// A sentence for the AI's instructions saying which language the person reads, or "" in English. The prompts stay
    /// English; this asks only for what the person will read (replies, questions, notes, names) to be in their language.
    /// </summary>
    public static string AiLanguageNote
    {
        get
        {
            var name = Language switch
            {
                "fr" => "French",
                "de" => "German",
                "es" => "Spanish",
                "it" => "Italian",
                "pt" => "Portuguese",
                "zh-Hans" => "Simplified Chinese",
                "ja" => "Japanese",
                "ko" => "Korean",
                _ => null
            };
            if (name == null || _pseudo) return "";
            return $"The person uses PersonaBot in {name}. Write everything meant for them to read (replies, questions, remarks, notes, " +
                $"summaries and the names or reasons you give things) in {name}. If they write to you in another language, answer in that one.";
        }
    }

    /// <summary>
    /// For a host whose runtime does not report the device's language itself (Android reports it through Java): say
    /// what it is, as a language tag such as "pt-BR", before <see cref="Configure"/>.
    /// </summary>
    public static void SetSystemLanguage(string? tag)
    {
        Trace.WriteLine($"Loc.SetSystemLanguage enter: tag '{tag}', system was '{_system.Name}'");
        if (string.IsNullOrWhiteSpace(tag))
        {
            Trace.WriteLine("Loc.SetSystemLanguage exit: no tag given, system language unchanged");
            return;
        }
        if (tag == "pseudo")
        {
            // For layout checks from the command line: "Same as this device" then means the pseudo locale.
            _systemIsPseudo = true;
            Trace.WriteLine("Loc.SetSystemLanguage exit: the system language now stands for the pseudo locale");
            return;
        }
        _systemIsPseudo = false;
        try
        {
            _system = CultureInfo.GetCultureInfo(tag.Replace('_', '-'));
        }
        catch (CultureNotFoundException ex)
        {
            Trace.TraceWarning($"Loc.SetSystemLanguage: '{tag}' is not a culture this runtime knows ({ex.Message}); system language unchanged");
            return;
        }
        Trace.WriteLine($"Loc.SetSystemLanguage exit: system is now '{_system.Name}'");
    }

    /// <summary>Choose the language: null or "system" for the device's, an id from <see cref="Translations"/>, or "pseudo".</summary>
    public static void Configure(string? language)
    {
        Trace.WriteLine($"Loc.Configure enter: language '{language ?? "(null)"}', system '{_system.Name}'");
        _pseudo = language == "pseudo" || language is null or "system" && _systemIsPseudo;
        if (language is null or "system" or "pseudo") _culture = Supported(_system);
        else _culture = CultureInfo.GetCultureInfo(Translations.Any(l => l.Id == language) ? language : "en");
        // The UI culture also picks the right regional font for Chinese, Japanese and Korean text. Do not change
        // CurrentCulture: guest commands and network protocols retain their original numeric syntax.
        CultureInfo.CurrentUICulture = _culture;
        CultureInfo.DefaultThreadCurrentUICulture = _culture;
        Trace.WriteLine($"Loc.Configure exit: culture '{_culture.Name}', translation '{Language}', pseudo {_pseudo}");
    }

    /// <summary>The device's culture when PersonaBot has its language, otherwise English, so dates match the words around them.</summary>
    private static CultureInfo Supported(CultureInfo system)
    {
        for (var culture = system; !string.IsNullOrEmpty(culture.Name); culture = culture.Parent)
        {
            if (Translations.Any(t => t.Id == culture.Name)) return system;
        }
        return CultureInfo.GetCultureInfo("en");
    }

    /// <summary>The text in the chosen language. <paramref name="english"/> is both the key and the fallback.</summary>
    public static string Text(string english)
    {
        if (string.IsNullOrEmpty(english)) return english ?? "";
        if (_pseudo && english.StartsWith('[') && english.EndsWith(']')) return english;
        var translated = Resources.GetString(english, _culture) ?? english;
        return _pseudo ? Pseudo(translated) : translated;
    }

    /// <summary>
    /// The text for one particular use, when the same English words need a different translation there, or differ
    /// from another key only by capital letters (which compiled resource names cannot tell apart):
    /// <c>Loc.TextFor("desktop state", "LIVE")</c>. Translators see the context; the person never does.
    /// </summary>
    public static string TextFor(string context, string english)
    {
        if (string.IsNullOrEmpty(english)) return english ?? "";
        if (string.IsNullOrEmpty(context)) return Text(english);
        var translated = Resources.GetString(Key(context, english), _culture) ?? english;
        return _pseudo ? Pseudo(translated) : translated;
    }

    /// <summary>The catalogue's name for a text in a context: "LIVE [[desktop state]]".</summary>
    public static string Key(string context, string english) => english + " [[" + context + "]]";

    /// <summary>A translated sentence with values in it: <c>Loc.Format("{0} is ready", name)</c>. Numbers and dates follow the language.</summary>
    public static string Format(string english, params object?[] arguments)
    {
        if (arguments == null) return Text(english);
        return string.Format(_culture, Text(english), arguments);
    }

    /// <summary>
    /// A count with its noun: <c>Loc.Plural(n, "{0} file", "{0} files")</c>. {0} is the count and further arguments follow
    /// from {1}. French and Portuguese use the singular for zero too; Chinese, Japanese and Korean translate both alike.
    /// </summary>
    public static string Plural(long count, string one, string other, params object?[] arguments)
    {
        var single = count == 1 || count == 0 && Language is "fr" or "pt";
        var values = new object?[(arguments?.Length ?? 0) + 1];
        values[0] = count;
        arguments?.CopyTo(values, 1);
        return string.Format(_culture, Text(single ? one : other), values);
    }

    /// <summary>
    /// Marks English text as a key without translating it yet, for tables built before the language is known (static
    /// fields) or kept in English for another use. Pass the value to <see cref="Text"/> where it is shown.
    /// </summary>
    public static string Mark(string english) => english;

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
