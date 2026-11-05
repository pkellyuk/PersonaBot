namespace Automaton.Cli.Widgets;

/// <summary>Bounded lexical colour hints, never compilation, execution or a source transformation.</summary>
internal static class TranscriptSyntax
{
    internal const int MaximumCharacters = 262144;
    private const int MaximumSpans = 32768;
    private enum Language { Plain, Json, Jsonc, CSharp, JavaScript, Python, Sql, PowerShell, Shell, Diff }
    private static readonly HashSet<string> CodeWords = new(("abstract as async await base bool break byte case catch char class const continue decimal default delegate do double else enum event export extends false finally fixed float for foreach from function get if implements import in int interface internal is let lock long namespace new null object of operator out override package params private protected public readonly record ref return sbyte sealed set short sizeof stackalloc static string struct super switch this throw true try typeof uint ulong unchecked unsafe ushort using var virtual void volatile while with yield").Split(' '), StringComparer.Ordinal);
    private static readonly HashSet<string> PythonWords = new("and as assert async await break class continue def del elif else except False finally for from global if import in is lambda None nonlocal not or pass raise return True try while with yield".Split(' '), StringComparer.Ordinal);
    private static readonly HashSet<string> SqlWords = new("select from where join inner outer left right full on as insert into values update set delete create alter drop table index view distinct group by order having limit offset union all null true false case when then else end and or not is in like between exists asc desc primary key foreign references begin commit rollback with returning".Split(' '), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ShellWords = new("if then else elif fi for while until do done in case esac function select time export local readonly return break continue".Split(' '), StringComparer.Ordinal);
    private static readonly HashSet<string> PowerShellWords = new("if else elseif for while until do in function return break continue try catch finally throw param begin process end foreach switch filter class enum using true false null -eq -ne -lt -le -gt -ge -and -or -not".Split(' '), StringComparer.OrdinalIgnoreCase);

    internal static IReadOnlyList<TranscriptTextLine> Highlight(string text, string? language)
    {
        var dialect = Resolve(language);
        List<TranscriptStyleSpan>? styles = null;
        if (text.Length <= MaximumCharacters && dialect != Language.Plain)
            styles = dialect == Language.Diff ? Diff(text) : Scan(text, dialect);
        var lines = new List<TranscriptTextLine>(); var start = 0;
        foreach (var line in text.Split('\n'))
        {
            lines.Add(new(line, TranscriptLineKind.Code, TranscriptMarkdown.SliceStyles(styles, start, line.Length)));
            start += line.Length + 1;
        }
        return lines;
    }

    private static Language Resolve(string? info)
    {
        var name = (info ?? "").Trim().Split([' ', '\t'], 2)[0].ToLowerInvariant();
        return name switch
        {
            "json" => Language.Json, "jsonc" => Language.Jsonc,
            "csharp" or "cs" or "c#" => Language.CSharp,
            "javascript" or "js" or "jsx" or "typescript" or "ts" or "tsx" => Language.JavaScript,
            "python" or "py" => Language.Python, "sql" => Language.Sql,
            "powershell" or "ps1" or "pwsh" => Language.PowerShell,
            "bash" or "sh" or "shell" or "zsh" => Language.Shell,
            "diff" or "patch" => Language.Diff, _ => Language.Plain
        };
    }

    private static List<TranscriptStyleSpan>? Scan(string text, Language language)
    {
        List<TranscriptStyleSpan> spans = [];
        bool At(int index, string marker) => text.AsSpan(index).StartsWith(marker, StringComparison.Ordinal);
        var json = language is Language.Json or Language.Jsonc;
        var cStyle = language is Language.CSharp or Language.JavaScript or Language.Jsonc;
        for (var i = 0; i < text.Length;)
        {
            var start = i; var character = text[i]; var style = TranscriptInlineStyle.None;
            if (cStyle && At(i, "/*") || language == Language.Sql && At(i, "/*") || language == Language.PowerShell && At(i, "<#"))
            {
                var close = language == Language.PowerShell ? "#>" : "*/";
                var end = text.IndexOf(close, i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2; style = TranscriptInlineStyle.Comment;
            }
            else if (cStyle && At(i, "//") || language == Language.Sql && At(i, "--") ||
                character == '#' && (language is Language.Python or Language.PowerShell || language == Language.Shell && (i == 0 || char.IsWhiteSpace(text[i - 1]) || ";()".Contains(text[i - 1]))))
            {
                var end = text.IndexOf('\n', i); i = end < 0 ? text.Length : end; style = TranscriptInlineStyle.Comment;
            }
            else if (character == '"' || !json && (character == '\'' || language == Language.JavaScript && character == '`') ||
                language == Language.CSharp && character == '@' && i + 1 < text.Length && text[i + 1] == '"')
            {
                var verbatim = character == '@'; if (verbatim) i++;
                var quote = text[i]; var delimiter = 1;
                if (language is Language.CSharp or Language.Python && quote is '\'' or '"')
                {
                    var count = 0; var maximum = language == Language.Python ? 3 : text.Length - i;
                    while (count < maximum && i + count < text.Length && text[i + count] == quote) count++;
                    if (count >= 3 && (language == Language.Python || quote == '"')) delimiter = language == Language.Python ? 3 : count;
                }
                i += delimiter;
                var multiline = delimiter > 1 || verbatim || quote == '`' || language is Language.Sql or Language.Shell or Language.PowerShell;
                while (i < text.Length)
                {
                    if (text[i] == '\n' && !multiline) break;
                    if (text[i] == quote)
                    {
                        if (delimiter == 1 && (verbatim || language is Language.Sql or Language.PowerShell) && i + 1 < text.Length && text[i + 1] == quote) { i += 2; continue; }
                        if (delimiter > 1)
                        {
                            var count = 0; while (count < delimiter && i + count < text.Length && text[i + count] == quote) count++;
                            if (count < delimiter) { i += count; continue; }
                        }
                        i += delimiter; break;
                    }
                    var escape = language == Language.PowerShell ? '`' : '\\';
                    var escapes = !verbatim && !(language == Language.CSharp && delimiter > 1) && language != Language.Sql &&
                        !(quote == '\'' && language is Language.Shell or Language.PowerShell);
                    if (escapes && text[i] == escape && i + 1 < text.Length) i += 2; else i++;
                }
                var next = i; while (next < text.Length && char.IsWhiteSpace(text[next])) next++;
                style = json && next < text.Length && text[next] == ':' || language == Language.Sql && quote == '"'
                    ? TranscriptInlineStyle.Property : TranscriptInlineStyle.String;
            }
            else if (character == '$' && language is Language.PowerShell or Language.Shell)
            {
                i++;
                if (i < text.Length && text[i] == '{') { var end = text.IndexOf('}', i + 1); i = end < 0 ? text.Length : end + 1; }
                else while (i < text.Length && (char.IsLetterOrDigit(text[i]) || "_:?".Contains(text[i]))) i++;
                style = TranscriptInlineStyle.Property;
            }
            else if (char.IsDigit(character) || character is '-' or '.' && i + 1 < text.Length && char.IsDigit(text[i + 1]))
            {
                i++;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '.' or '_' || text[i] is '+' or '-' && text[i - 1] is 'e' or 'E' or 'p' or 'P')) i++;
                style = TranscriptInlineStyle.Number;
            }
            else if (char.IsLetter(character) || character == '_' || language == Language.PowerShell && character == '-' && i + 1 < text.Length && char.IsLetter(text[i + 1]))
            {
                i++;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_' || language == Language.PowerShell && text[i] == '-')) i++;
                var word = text[start..i];
                var keyword = language switch
                {
                    Language.Json or Language.Jsonc => word is "true" or "false" or "null",
                    Language.Python => PythonWords.Contains(word), Language.Sql => SqlWords.Contains(word),
                    Language.Shell => ShellWords.Contains(word), Language.PowerShell => PowerShellWords.Contains(word), _ => CodeWords.Contains(word)
                };
                if (keyword) style = TranscriptInlineStyle.Keyword;
            }
            else i++;
            if (style == TranscriptInlineStyle.None) continue;
            spans.Add(new(start, i - start, style));
            if (spans.Count > MaximumSpans) return null;
        }
        return spans;
    }

    private static List<TranscriptStyleSpan>? Diff(string text)
    {
        List<TranscriptStyleSpan> spans = []; var start = 0;
        foreach (var line in text.Split('\n'))
        {
            var style = line.StartsWith("@@", StringComparison.Ordinal) ? TranscriptInlineStyle.Keyword
                : line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal) ? TranscriptInlineStyle.Property
                : line.StartsWith('+') ? TranscriptInlineStyle.Added : line.StartsWith('-') ? TranscriptInlineStyle.Removed : TranscriptInlineStyle.None;
            if (style != TranscriptInlineStyle.None) spans.Add(new(start, line.Length, style));
            if (spans.Count > MaximumSpans) return null;
            start += line.Length + 1;
        }
        return spans;
    }
}
