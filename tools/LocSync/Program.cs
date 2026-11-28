// Keeps PersonaBot's translation catalogue in step with the source.
//
//   dotnet run --project tools/LocSync                    rewrite Strings.resx from the source, report each language
//   dotnet run --project tools/LocSync -- --check         change nothing; exit 1 if anything is out of step
//   dotnet run --project tools/LocSync -- --prune         also drop translations of keys nothing uses any more
//   dotnet run --project tools/LocSync -- --export keys.json            the keys and where each is used, for translating
//   dotnet run --project tools/LocSync -- --import fr translated.json   merge { "English": "Français" } into Strings.fr.resx
//
// Strings.resx (src/PersonaBot.Core) lists every English text passed to Loc.Text, Loc.Format, Loc.Mark or
// Loc.Plural; Strings.[language].resx translate them. LocalisationTests fails the build's tests when they drift.
using System.Text.Encodings.Web;
using System.Text.Json;
using PersonaBot.Tools;

var check = args.Contains("--check");
var prune = args.Contains("--prune");
string? Option(string name, int offset = 1)
{
    var at = Array.IndexOf(args, name);
    return at >= 0 && at + offset < args.Length ? args[at + offset] : null;
}

var repository = Directory.GetCurrentDirectory();
while (repository != null && !File.Exists(Path.Combine(repository, "src", "PersonaBot.Core", "Loc.cs"))) repository = Path.GetDirectoryName(repository);
if (repository == null)
{
    Console.Error.WriteLine("Run this from inside the PersonaBot repository (src/PersonaBot.Core/Loc.cs was not found).");
    return 2;
}
var source = Path.Combine(repository, "src");
var core = Path.Combine(source, "PersonaBot.Core");
var neutral = Path.Combine(core, "Strings.resx");
Console.WriteLine($"LocSync: scanning {source}");
var keys = LocKeys.Scan(source);
Console.WriteLine($"LocSync: {keys.Count} keys in the source");

var failed = false;
var clash = keys.Keys.GroupBy(k => k, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList();
foreach (var group in clash)
{
    // .resx names are matched without regard to case when they are compiled, so these would overwrite each other.
    Console.WriteLine("CASE CLASH: " + string.Join(" / ", group.Select(k => $"\"{k}\" ({keys[k]})")));
    failed = true;
}

foreach (var problem in LocKeys.CallProblems(source))
{
    Console.WriteLine("BAD CALL: " + problem);
    failed = true;
}

if (Option("--export") is { } exportPath)
{
    var listed = keys.Select(k => new { key = k.Key, where = k.Value }).ToArray();
    File.WriteAllText(exportPath, JsonSerializer.Serialize(listed, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    Console.WriteLine($"LocSync: wrote {listed.Length} keys to {exportPath}");
}

var existing = File.Exists(neutral) ? LocKeys.Read(neutral).Select(e => e.Key).ToList() : [];
var added = keys.Keys.Except(existing, StringComparer.Ordinal).ToList();
var removed = existing.Except(keys.Keys, StringComparer.Ordinal).ToList();
if (added.Count + removed.Count > 0)
{
    Console.WriteLine($"Strings.resx: {added.Count} key(s) to add, {removed.Count} to remove.");
    foreach (var key in added.Take(20)) Console.WriteLine($"  + \"{key}\"  ({keys[key]})");
    foreach (var key in removed.Take(20)) Console.WriteLine($"  - \"{key}\"");
    if (check) failed = true;
    else
    {
        LocKeys.Write(neutral, keys.Keys.Select(k => new KeyValuePair<string, string>(k, LocKeys.English(k))));
        Console.WriteLine("Strings.resx: rewritten.");
    }
}
else Console.WriteLine("Strings.resx: in step with the source.");

if (Option("--import") is { } importLanguage)
{
    var importPath = Option("--import", 2);
    if (importPath == null || !File.Exists(importPath))
    {
        Console.Error.WriteLine("--import needs a language and a JSON file: --import fr translated.json");
        return 2;
    }
    var incoming = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(importPath)) ?? [];
    var target = Path.Combine(core, $"Strings.{importLanguage}.resx");
    var merged = File.Exists(target) ? LocKeys.Read(target).GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal);
    var taken = 0;
    foreach (var (key, value) in incoming)
    {
        if (!keys.ContainsKey(key)) continue;
        merged[key] = value;
        taken++;
    }
    LocKeys.Write(target, merged);
    Console.WriteLine($"Strings.{importLanguage}.resx: took {taken} of {incoming.Count} translations ({incoming.Count - taken} were for keys the source doesn't have).");
}

foreach (var file in Directory.EnumerateFiles(core, "Strings.*.resx").OrderBy(f => f, StringComparer.Ordinal))
{
    var language = Path.GetFileNameWithoutExtension(file)["Strings.".Length..];
    var entries = LocKeys.Read(file);
    if (prune && !check)
    {
        var kept = entries.Where(e => keys.ContainsKey(e.Key)).ToList();
        if (kept.Count != entries.Count)
        {
            LocKeys.Write(file, kept);
            Console.WriteLine($"Strings.{language}.resx: dropped {entries.Count - kept.Count} unused translation(s).");
            entries = kept;
        }
    }
    var problems = LocKeys.Problems(keys.Keys, entries, language);
    Console.WriteLine($"Strings.{language}.resx: {entries.Count} translations, {problems.Count} problem(s).");
    foreach (var problem in problems.Take(check ? 40 : 12)) Console.WriteLine("  " + problem);
    if (problems.Count > 0) failed = true;
}

Console.WriteLine(failed ? "LocSync: out of step (see above)." : "LocSync: everything is in step.");
return check && failed ? 1 : 0;
