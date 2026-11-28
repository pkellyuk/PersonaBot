using System.Globalization;
using System.Runtime.CompilerServices;
using PersonaBot;
using PersonaBot.Tools;
using Xunit;

/// <summary>
/// The translations stay complete: every text the source passes to Loc is listed in Strings.resx, and every language
/// PersonaBot offers translates every one of them, with the same placeholders. When one fails after a text changes,
/// run <c>dotnet run --project tools/LocSync</c> and translate what it lists.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class LocalisationTests
{
    /// <summary>The tests read English whatever language this PC uses.</summary>
    [ModuleInitializer]
    internal static void UseEnglish() => Loc.Configure("en");

    private static string SourceFolder([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, ".."));

    private static string CoreFolder => Path.Combine(SourceFolder(), "PersonaBot.Core");

    [Fact]
    public void StringsResxListsExactlyTheTextsTheSourceUses()
    {
        var keys = LocKeys.Scan(SourceFolder());
        var listed = LocKeys.Read(Path.Combine(CoreFolder, "Strings.resx"));

        var missing = keys.Keys.Except(listed.Select(e => e.Key), StringComparer.Ordinal).Select(k => $"{k}  ({keys[k]})").ToList();
        var unused = listed.Select(e => e.Key).Except(keys.Keys, StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, "Not in Strings.resx (run tools/LocSync):\n" + string.Join("\n", missing.Take(20)));
        Assert.True(unused.Count == 0, "In Strings.resx but no longer used (run tools/LocSync):\n" + string.Join("\n", unused.Take(20)));
        // The English file returns the text itself, without the [[context]] a key may carry.
        Assert.All(listed, entry => Assert.Equal(LocKeys.English(entry.Key), entry.Value));
        Assert.True(keys.Count > 1500, $"Only {keys.Count} keys were found: the scan is not seeing the source.");
    }

    [Fact]
    public void EveryFormattedTextIsGivenAValueForEachPlaceholder()
    {
        // A {1} with nothing to fill it throws when the line runs, in every language.
        var problems = LocKeys.CallProblems(SourceFolder());
        Assert.True(problems.Count == 0, string.Join("\n", problems.Take(25)));
    }

    [Fact]
    public void NoTwoTextsDifferOnlyByCapitalLetters()
    {
        // Compiled resource names ignore case (MSB3568 drops one of the pair), so such texts need Loc.TextFor.
        var clashes = LocKeys.Scan(SourceFolder()).Keys.GroupBy(k => k, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => string.Join(" / ", g)).ToList();
        Assert.True(clashes.Count == 0, "Give one of each pair a context with Loc.TextFor:\n" + string.Join("\n", clashes));
    }

    public static TheoryData<string> Languages => new(Loc.Translations.Where(t => t.Id != "en").Select(t => t.Id));

    [Theory]
    [MemberData(nameof(Languages))]
    public void EveryLanguageTranslatesEveryText(string language)
    {
        var file = Path.Combine(CoreFolder, $"Strings.{language}.resx");
        Assert.True(File.Exists(file), $"{file} is missing.");
        var keys = LocKeys.Scan(SourceFolder());

        var problems = LocKeys.Problems(keys.Keys, LocKeys.Read(file), language);

        Assert.True(problems.Count == 0, $"{problems.Count} problem(s) in Strings.{language}.resx:\n" + string.Join("\n", problems.Take(25)));
    }

    [Fact]
    public void EveryTranslationFileBelongsToAnOfferedLanguage()
    {
        var files = Directory.EnumerateFiles(CoreFolder, "Strings.*.resx").Select(f => Path.GetFileNameWithoutExtension(f)["Strings.".Length..]).ToList();
        var offered = Loc.Translations.Where(t => t.Id != "en").Select(t => t.Id).ToList();
        Assert.Equal(offered.OrderBy(l => l, StringComparer.Ordinal), files.OrderBy(l => l, StringComparer.Ordinal));
    }

    [Fact]
    public void TheChosenLanguageIsUsedAndEnglishIsTheFallback()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            foreach (var language in Loc.Translations.Where(t => t.Id != "en"))
            {
                Loc.Configure(language.Id);
                Assert.Equal(language.Id, Loc.Language);
                Assert.NotEqual("Save settings", Loc.Text("Save settings"));
                Assert.Equal("A text nobody translated", Loc.Text("A text nobody translated"));
                // A context never reaches the person, translated or not.
                Assert.DoesNotContain("[[", Loc.TextFor("desktop state", "LIVE"));
                Assert.Equal("Untranslated", Loc.TextFor("no such context", "Untranslated"));
            }
            // Formats follow the language; the PC's own number and date settings are left alone.
            Loc.Configure("de");
            Assert.Equal("Einstellungen", Loc.Text("Settings"));
            Assert.Contains("4.096", Loc.Format("RAM: {0:N0} MB", 4096));
            Assert.Same(before, CultureInfo.CurrentCulture);
            Loc.Configure("no-such-language");
            Assert.Equal("en", Loc.Language);
        }
        finally { Loc.Configure("en"); }
    }

    [Fact]
    public void TheDevicesLanguageIsFollowedWhenPersonaBotHasIt()
    {
        try
        {
            // A regional form uses its language's translation; a language PersonaBot lacks gets English.
            foreach (var (device, expected) in new[] { ("pt-PT", "pt"), ("pt-BR", "pt"), ("fr-CA", "fr"), ("zh-CN", "zh-Hans"), ("zh-Hans-SG", "zh-Hans"), ("ja-JP", "ja"), ("nl-NL", "en"), ("zh-TW", "en") })
            {
                Loc.SetSystemLanguage(device);
                Loc.Configure("system");
                Assert.Equal(expected, Loc.Language);
            }
            Loc.SetSystemLanguage("de-AT");
            Loc.Configure(null);
            Assert.Equal("de", Loc.Language);
            Assert.Equal("de-AT", Loc.Culture.Name);
        }
        finally
        {
            Loc.SetSystemLanguage("en-GB");
            Loc.Configure("en");
        }
    }

    [Fact]
    public void AStoreInstallTakesTheFirstOfThePersonsLanguagesThatIsTranslated()
    {
        // Windows lists the person's languages in order; a packaged app can't rely on the UI culture for this.
        Assert.Equal("fr-CA", WindowsLanguages.FirstTranslated(["nl-NL", "fr-CA", "en-US"]));
        Assert.Equal("en-GB", WindowsLanguages.FirstTranslated(["en-GB", "ja-JP"]));
        Assert.Equal("zh-CN", WindowsLanguages.FirstTranslated(["zh-CN"]));
        Assert.Null(WindowsLanguages.FirstTranslated(["nl-NL", "not a language", "zh-TW"]));
        Assert.Null(WindowsLanguages.FirstTranslated([]));
        // On this PC the list is readable and names real cultures (or is empty on a stripped-down Windows).
        Assert.All(WindowsLanguages.PreferredLanguages(), tag => Assert.False(string.IsNullOrWhiteSpace(tag)));
    }

    [Fact]
    public void CountsChooseSingularOrPluralByTheLanguagesRule()
    {
        try
        {
            Loc.Configure("en");
            Assert.Equal("1 recording", Loc.Plural(1, "{0} recording", "{0} recordings"));
            Assert.Equal("0 recordings", Loc.Plural(0, "{0} recording", "{0} recordings"));
            Assert.Equal("2 recordings", Loc.Plural(2, "{0} recording", "{0} recordings"));
            // French counts nothing as singular: the singular text is asked for, whatever its translation says.
            Loc.Configure("fr");
            Assert.Equal(Loc.Format("{0} recording", 0), Loc.Plural(0, "{0} recording", "{0} recordings"));
            Assert.Equal(Loc.Format("{0} recordings", 2), Loc.Plural(2, "{0} recording", "{0} recordings"));
        }
        finally { Loc.Configure("en"); }
    }

    [Fact]
    public void ThePseudoLanguageMarksEveryTranslatedTextAndKeepsPlaceholders()
    {
        try
        {
            Loc.Configure("pseudo");
            Assert.Contains("{0:N0}", Loc.Text("RAM: {0:N0} MB"));
            Assert.StartsWith("[", Loc.Format("RAM: {0:N0} MB", 4096));
            Assert.StartsWith("[", Loc.TextFor("desktop state", "LIVE"));
        }
        finally { Loc.Configure("en"); }
    }
}

/// <summary>
/// Tests that switch PersonaBot's language. The language is one setting for the whole process, so these run on their
/// own, never beside tests that read English text.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LanguageCollection
{
    public const string Name = "PersonaBot language";
}
