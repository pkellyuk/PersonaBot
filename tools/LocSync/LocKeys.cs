using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace PersonaBot.Tools;

/// <summary>
/// The translation catalogue's bookkeeping, shared by the LocSync tool and LocalisationTests: finds every key the
/// source passes to Loc (Loc.Text, Loc.Format, Loc.Mark, Loc.Plural), and reads, writes and checks the .resx files
/// that hold the keys (Strings.resx) and their translations (Strings.[language].resx).
/// </summary>
public static class LocKeys
{
    /// <summary>The projects whose text is translated. Tests are left out: they use made-up keys on purpose.</summary>
    public static readonly string[] Projects =
    [
        "PersonaBot.Core", "PersonaBot.UI", "PersonaBot.Desktop", "PersonaBot.Android", "PersonaBot.AndroidCompanion", "PersonaBot.Mac"
    ];

    private static readonly Regex Placeholder = new(@"\{\{|\}\}|\{\d+(?:,-?\d+)?(?::[^{}]*)?\}", RegexOptions.CultureInvariant);

    /// <summary>Every key in the source under <paramref name="sourceFolder"/> (the repository's src folder), with one place it is used.</summary>
    public static SortedDictionary<string, string> Scan(string sourceFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFolder);
        if (!Directory.Exists(sourceFolder)) throw new DirectoryNotFoundException(sourceFolder);
        var keys = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var project in Projects)
        {
            var folder = Path.Combine(sourceFolder, project);
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
            foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourceFolder, file).Replace('\\', '/');
                if (relative.Contains("/obj/") || relative.Contains("/bin/")) continue;
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), new CSharpParseOptions(LanguageVersion.Preview), file);
                foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var arguments = invocation.ArgumentList.Arguments;
                    var where = relative + ":" + (invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
                    switch (invocation.Expression.ToString())
                    {
                        case "Loc.Text" or "Loc.Format" or "Loc.Mark" when arguments.Count >= 1:
                            foreach (var key in Constants(arguments[0].Expression)) keys.TryAdd(key, where);
                            break;
                        case "Loc.TextFor" when arguments.Count >= 2:
                            // A text in a context is listed as "text [[context]]" (Loc.Key).
                            foreach (var context in Constants(arguments[0].Expression))
                                foreach (var key in Constants(arguments[1].Expression)) keys.TryAdd(key + " [[" + context + "]]", where);
                            break;
                        case "Loc.Plural" when arguments.Count >= 3:
                            foreach (var key in Constants(arguments[1].Expression).Concat(Constants(arguments[2].Expression))) keys.TryAdd(key, where);
                            break;
                    }
                }
            }
        }
        return keys;
    }

    /// <summary>
    /// Calls that would throw when they run: a Loc.Format or Loc.Plural whose text has a placeholder ({2}) that no
    /// argument fills. Each is given as "file:line: what is wrong".
    /// </summary>
    public static List<string> CallProblems(string sourceFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFolder);
        if (!Directory.Exists(sourceFolder)) throw new DirectoryNotFoundException(sourceFolder);
        var problems = new List<string>();
        foreach (var project in Projects)
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(sourceFolder, project), "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourceFolder, file).Replace('\\', '/');
                if (relative.Contains("/obj/") || relative.Contains("/bin/")) continue;
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), new CSharpParseOptions(LanguageVersion.Preview), file);
                foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var arguments = invocation.ArgumentList.Arguments;
                    var name = invocation.Expression.ToString();
                    IEnumerable<string> texts;
                    int supplied;
                    if (name == "Loc.Format" && arguments.Count >= 1)
                    {
                        texts = Constants(arguments[0].Expression);
                        supplied = arguments.Count - 1;
                        // One argument that is itself a list (an array, a spread) can stand for any number of values.
                        if (arguments.Count == 2 && arguments[1].Expression is CollectionExpressionSyntax or ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax or IdentifierNameSyntax { Identifier.Text: "arguments" or "args" or "values" })
                            continue;
                    }
                    else if (name == "Loc.Plural" && arguments.Count >= 3)
                    {
                        texts = Constants(arguments[1].Expression).Concat(Constants(arguments[2].Expression));
                        supplied = arguments.Count - 2; // the count is {0}
                    }
                    else continue;
                    foreach (var text in texts)
                    {
                        var highest = Placeholder.Matches(text).Select(m => m.Value).Where(v => v is not ("{{" or "}}"))
                            .Select(v => int.Parse(Regex.Match(v, @"\d+").Value)).DefaultIfEmpty(-1).Max();
                        if (highest >= supplied)
                            problems.Add($"{relative}:{invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: \"{text}\" uses {{{highest}}} but {name} is given {supplied} value(s).");
                    }
                }
            }
        }
        return problems;
    }

    /// <summary>
    /// The string(s) an argument can be when it is written out in the call: a literal, literals joined with +, or a
    /// choice between them (a ? "x" : "y", a switch). A variable gives nothing: its text is marked where it is defined.
    /// </summary>
    private static IEnumerable<string> Constants(ExpressionSyntax expression)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Constants(parenthesized.Expression);
            case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                return literal.Token.ValueText.Length == 0 ? [] : [literal.Token.ValueText];
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression):
            {
                var left = Constants(binary.Left).ToList();
                var right = Constants(binary.Right).ToList();
                // Only literal + literal is one key; anything else being added is not text that can be looked up.
                return left.Count == 1 && right.Count == 1 && IsPlain(binary.Left) && IsPlain(binary.Right) ? [left[0] + right[0]] : [];
            }
            case ConditionalExpressionSyntax conditional:
                return Constants(conditional.WhenTrue).Concat(Constants(conditional.WhenFalse));
            case SwitchExpressionSyntax chosen:
                return chosen.Arms.SelectMany(arm => Constants(arm.Expression));
            case BinaryExpressionSyntax coalesce when coalesce.IsKind(SyntaxKind.CoalesceExpression):
                return Constants(coalesce.Right);
            default:
                return [];
        }
    }

    private static bool IsPlain(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsPlain(parenthesized.Expression),
        LiteralExpressionSyntax literal => literal.IsKind(SyntaxKind.StringLiteralExpression),
        BinaryExpressionSyntax binary => binary.IsKind(SyntaxKind.AddExpression) && IsPlain(binary.Left) && IsPlain(binary.Right),
        _ => false
    };

    /// <summary>The English text of a key: the key itself, without the " [[context]]" that Loc.TextFor adds.</summary>
    public static string English(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var at = key.EndsWith("]]", StringComparison.Ordinal) ? key.LastIndexOf(" [[", StringComparison.Ordinal) : -1;
        return at > 0 ? key[..at] : key;
    }

    /// <summary>The name → value pairs of a .resx file, in file order.</summary>
    public static List<KeyValuePair<string, string>> Read(string resxPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resxPath);
        var entries = new List<KeyValuePair<string, string>>();
        var document = XDocument.Load(resxPath, LoadOptions.PreserveWhitespace);
        foreach (var data in document.Root!.Elements("data"))
        {
            var name = data.Attribute("name")?.Value ?? throw new InvalidDataException($"{resxPath}: a data element has no name.");
            entries.Add(new(name, data.Element("value")?.Value ?? ""));
        }
        return entries;
    }

    /// <summary>Writes a .resx file with these entries, sorted by name so that changes read well in a diff.</summary>
    public static void Write(string resxPath, IEnumerable<KeyValuePair<string, string>> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resxPath);
        ArgumentNullException.ThrowIfNull(entries);
        // Entitize: a line break inside a name must be written as &#xA;, or reading the file back turns it into a space.
        var settings = new XmlWriterSettings { Indent = true, IndentChars = "  ", Encoding = new UTF8Encoding(false), NewLineChars = "\n", NewLineHandling = NewLineHandling.Entitize };
        using var writer = XmlWriter.Create(resxPath, settings);
        writer.WriteStartDocument();
        writer.WriteStartElement("root");
        foreach (var (header, value) in new[] { ("resmimetype", "text/microsoft-resx"), ("version", "2.0") })
        {
            writer.WriteStartElement("resheader");
            writer.WriteAttributeString("name", header);
            writer.WriteElementString("value", value);
            writer.WriteEndElement();
        }
        foreach (var entry in entries.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            writer.WriteStartElement("data");
            writer.WriteAttributeString("name", entry.Key);
            writer.WriteAttributeString("xml", "space", null, "preserve");
            writer.WriteElementString("value", entry.Value);
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    /// <summary>The {0}, {1:N0}… placeholders of a format string, sorted, as one comparable string.</summary>
    public static string Placeholders(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return string.Join(" ", Placeholder.Matches(text).Select(m => m.Value).Where(v => v is not ("{{" or "}}")).OrderBy(v => v, StringComparer.Ordinal));
    }

    /// <summary>Whether string.Format accepts the text (a stray { or } makes it throw).</summary>
    private static bool IsFormat(string text)
    {
        try
        {
            _ = string.Format(text, Enumerable.Repeat<object>(0, 16).ToArray());
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// What is wrong with a translation file: keys it lacks, keys nothing uses any more, and translations whose
    /// placeholders or surrounding spaces differ from the English. Empty when it is complete and sound.
    /// </summary>
    public static List<string> Problems(IReadOnlyCollection<string> keys, IReadOnlyList<KeyValuePair<string, string>> translation, string language)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(translation);
        var problems = new List<string>();
        var translated = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in translation)
        {
            if (!translated.TryAdd(entry.Key, entry.Value)) problems.Add($"{language}: \"{entry.Key}\" is there twice.");
        }
        foreach (var name in keys)
        {
            if (!translated.TryGetValue(name, out var value))
            {
                problems.Add($"{language}: no translation of \"{name}\".");
                continue;
            }
            var key = English(name);
            if (value.Contains("[[", StringComparison.Ordinal)) problems.Add($"{language}: the translation of \"{name}\" still carries the [[context]]: \"{value}\".");
            if (string.IsNullOrWhiteSpace(value) && !string.IsNullOrWhiteSpace(key)) problems.Add($"{language}: the translation of \"{key}\" is empty.");
            if (Placeholders(key) != Placeholders(value)) problems.Add($"{language}: \"{key}\" has placeholders {Placeholders(key)} but its translation has {Placeholders(value)}: \"{value}\".");
            if (char.IsWhiteSpace(key[0]) != (value.Length > 0 && char.IsWhiteSpace(value[0])) || char.IsWhiteSpace(key[^1]) != (value.Length > 0 && char.IsWhiteSpace(value[^1])))
                problems.Add($"{language}: \"{key}\" starts or ends with a space and its translation \"{value}\" doesn't match (or the other way round).");
            if (IsFormat(key) && !IsFormat(value)) problems.Add($"{language}: the translation of \"{key}\" isn't a valid format string: \"{value}\".");
        }
        var wanted = keys as ISet<string> ?? new HashSet<string>(keys, StringComparer.Ordinal);
        foreach (var key in translated.Keys.Where(k => !wanted.Contains(k)))
            problems.Add($"{language}: \"{key}\" is translated but no longer used.");
        return problems;
    }
}
