using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Terminal.Gui;
using Xunit;
using TAttribute = Terminal.Gui.Attribute;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class TranscriptSyntaxTests : IDisposable
{
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    public TranscriptSyntaxTests() { Application.Init(new FakeDriver()); CliTheme.Apply("Grape"); SynchronizationContext.SetSynchronizationContext(_context); }
    public void Dispose() { Application.Shutdown(); SynchronizationContext.SetSynchronizationContext(_context); }
    private static TranscriptInlineStyle Style(IReadOnlyList<TranscriptTextLine> lines, string token)
    {
        var line = lines.First(item => item.Text.Contains(token, StringComparison.Ordinal)); var index = line.Text.IndexOf(token, StringComparison.Ordinal);
        return line.Styles?.FirstOrDefault(span => span.Start <= index && index < span.Start + span.Length).Style ?? TranscriptInlineStyle.None;
    }
    private static void Complete(string source, IReadOnlyList<TranscriptTextLine> lines)
    {
        Assert.Equal(source, string.Join('\n', lines.Select(line => line.Text)));
        foreach (var line in lines)
        {
            var end = 0;
            foreach (var span in line.Styles ?? [])
            {
                Assert.InRange(span.Start, end, line.Text.Length - 1); Assert.InRange(span.Length, 1, line.Text.Length - span.Start);
                end = span.Start + span.Length;
            }
        }
    }

    [Theory]
    [InlineData("csharp")]
    [InlineData("cs")]
    [InlineData("c#")]
    [InlineData("javascript")]
    [InlineData("ts")]
    public void Common_code_aliases_colour_keywords_strings_numbers_and_comments_without_changing_text(string language)
    {
        const string source = "  var amount = 1.25e-3;\nvar text = \"if // literal\"; // comment\n";
        var lines = TranscriptSyntax.Highlight(source, language); Complete(source, lines);
        Assert.Equal(TranscriptInlineStyle.Keyword, Style(lines, "var")); Assert.Equal(TranscriptInlineStyle.Number, Style(lines, "1.25e-3"));
        Assert.Equal(TranscriptInlineStyle.String, Style(lines, "if // literal")); Assert.Equal(TranscriptInlineStyle.Comment, Style(lines, "// comment"));
        Assert.Equal(TranscriptInlineStyle.None, Style(lines, "amount"));
    }

    [Fact]
    public void Json_and_jsonc_distinguish_escaped_keys_values_and_comments()
    {
        const string json = "{\"key\\\"quoted\": \"true // value\", \"count\": -12.5e+2, \"ok\": true, \"empty\": null}";
        var lines = TranscriptSyntax.Highlight(json, "JSON"); Complete(json, lines);
        Assert.Equal(TranscriptInlineStyle.Property, Style(lines, "key")); Assert.Equal(TranscriptInlineStyle.String, Style(lines, "true // value"));
        Assert.Equal(TranscriptInlineStyle.Number, Style(lines, "-12.5e+2")); Assert.Equal(TranscriptInlineStyle.Keyword, Style(lines, "null"));
        var commented = TranscriptSyntax.Highlight("// jsonc\n{\"ok\":true}", "jsonc"); Assert.Equal(TranscriptInlineStyle.Comment, Style(commented, "// jsonc"));
        var tool = TranscriptMarkdown.FormatTool("Result: " + json, 80); Assert.Equal(TranscriptInlineStyle.Property, Style(tool, "key"));
    }

    [Theory]
    [InlineData("csharp", "/* first\nsecond */\nreturn 42;", "second", "return")]
    [InlineData("powershell", "<# first\nsecond #>\nRETURN 42", "second", "RETURN")]
    [InlineData("sql", "/* first\nsecond */\nSELECT 42", "second", "SELECT")]
    public void Multiline_comments_end_before_later_code(string language, string source, string comment, string keyword)
    {
        var lines = TranscriptSyntax.Highlight(source, language); Complete(source, lines);
        Assert.Equal(TranscriptInlineStyle.Comment, Style(lines, comment)); Assert.Equal(TranscriptInlineStyle.Keyword, Style(lines, keyword));
    }

    [Theory]
    [InlineData("python", "def work():\n  text = '''first\nif literal\nlast'''\n  return 3", "if literal", "return")]
    [InlineData("csharp", "var s = @\"first\nif \"\"literal\"\"\nlast\";\nreturn 3;", "if", "return")]
    [InlineData("csharp", "var s = \"\"\"first\nif literal\nlast\"\"\";\nreturn 3;", "if", "return")]
    [InlineData("js", "const s = `first\nif literal\nlast`;\nreturn 3;", "if", "return")]
    public void Multiline_string_forms_keep_their_state_across_physical_lines(string language, string source, string literal, string keyword)
    {
        var lines = TranscriptSyntax.Highlight(source, language); Complete(source, lines);
        Assert.Equal(TranscriptInlineStyle.String, Style(lines, literal)); Assert.Equal(TranscriptInlineStyle.Keyword, Style(lines, keyword));
    }

    [Fact]
    public void Shell_and_powershell_use_their_quote_escape_comment_and_case_rules()
    {
        const string shell = "if true; then\n echo foo#bar '$name \\' ; return 1 # comment\nfi\nIF";
        var sh = TranscriptSyntax.Highlight(shell, "bash"); Complete(shell, sh);
        Assert.Equal(TranscriptInlineStyle.Keyword, Style(sh, "if")); Assert.Equal(TranscriptInlineStyle.None, Style(sh, "IF"));
        Assert.Equal(TranscriptInlineStyle.None, Style(sh, "foo#bar")); Assert.Equal(TranscriptInlineStyle.String, Style(sh, "$name"));
        Assert.Equal(TranscriptInlineStyle.Keyword, Style(sh, "return")); Assert.Equal(TranscriptInlineStyle.Comment, Style(sh, "# comment"));
        var ps = TranscriptSyntax.Highlight("IF ($count -eq 1) { $text = 'backtick`'; return 2 }", "pwsh");
        Assert.Equal(TranscriptInlineStyle.Keyword, Style(ps, "IF")); Assert.Equal(TranscriptInlineStyle.Property, Style(ps, "$count"));
        Assert.Equal(TranscriptInlineStyle.Keyword, Style(ps, "-eq")); Assert.Equal(TranscriptInlineStyle.Keyword, Style(ps, "return"));
    }

    [Fact]
    public void Sql_uses_doubled_quotes_and_keeps_backslash_literal_before_a_closing_quote()
    {
        const string source = "SELECT 'it''s -- literal', 'path\\' FROM \"Table\" -- comment";
        var lines = TranscriptSyntax.Highlight(source, "sql"); Complete(source, lines);
        Assert.Equal(TranscriptInlineStyle.String, Style(lines, "it''s")); Assert.Equal(TranscriptInlineStyle.Keyword, Style(lines, "FROM"));
        Assert.Equal(TranscriptInlineStyle.Property, Style(lines, "Table")); Assert.Equal(TranscriptInlineStyle.Comment, Style(lines, "-- comment"));
    }

    [Fact]
    public void Diff_colours_headers_hunks_additions_and_removals_and_preserves_context()
    {
        const string source = "--- old\n+++ new\n@@ -1 +1 @@\n-old value\n+new value\n unchanged\n";
        var lines = TranscriptSyntax.Highlight(source, "patch"); Complete(source, lines);
        Assert.Equal(TranscriptInlineStyle.Property, Style(lines, "--- old")); Assert.Equal(TranscriptInlineStyle.Keyword, Style(lines, "@@"));
        Assert.Equal(TranscriptInlineStyle.Removed, Style(lines, "-old value")); Assert.Equal(TranscriptInlineStyle.Added, Style(lines, "+new value"));
        Assert.Equal(TranscriptInlineStyle.None, Style(lines, "unchanged"));
    }

    [Fact]
    public void Unknown_languages_and_bounded_fallbacks_keep_complete_source_and_skip_colouring()
    {
        foreach (var language in new[] { "", "unknown-dialect" })
        {
            const string text = "var x = \"keep  spaces\";\n\n"; var plain = TranscriptSyntax.Highlight(text, language);
            Complete(text, plain); Assert.All(plain, line => Assert.Null(line.Styles));
        }
        var huge = "var " + new string('x', TranscriptSyntax.MaximumCharacters) + "\n";
        var oversized = TranscriptSyntax.Highlight(huge, "cs"); Complete(huge, oversized); Assert.All(oversized, line => Assert.Null(line.Styles));
        var dense = string.Concat(Enumerable.Repeat("true ", 40000));
        var capped = TranscriptSyntax.Highlight(dense, "json"); Complete(dense, capped); Assert.All(capped, line => Assert.Null(line.Styles));
    }

    [Fact]
    public void Incomplete_streaming_strings_and_comments_remain_complete_and_reparse_after_closing()
    {
        var open = TranscriptSyntax.Highlight("const s = `unfinished\nreturn literal", "js"); Assert.Equal(TranscriptInlineStyle.String, Style(open, "return"));
        var closed = TranscriptSyntax.Highlight("const s = `unfinished\nreturn literal`; return 2", "js");
        Assert.Contains(closed.Last().Styles!, span => span.Style == TranscriptInlineStyle.Keyword && closed.Last().Text.Substring(span.Start, span.Length) == "return");
        var regular = TranscriptSyntax.Highlight("var s = \"unfinished\nreturn 2", "cs"); Assert.Equal(TranscriptInlineStyle.Keyword, Style(regular, "return"));
        const string comment = "/* unfinished\nall still comment"; var comments = TranscriptSyntax.Highlight(comment, "cs"); Complete(comment, comments);
        Assert.Equal(TranscriptInlineStyle.Comment, Style(comments, "all still"));
    }

    [Fact]
    public void Long_runs_of_python_quotes_make_forward_progress_and_resume_keyword_colouring()
    {
        var source = new string('\'', 60000) + "\nreturn 1";
        var lines = TranscriptSyntax.Highlight(source, "py"); Complete(source, lines);
        Assert.Equal(TranscriptInlineStyle.Keyword, Style(lines, "return"));
    }

    [Fact]
    public void Markdown_code_preserves_trailing_blank_lines_and_indented_token_offsets()
    {
        var lines = TranscriptMarkdown.Format("> ```cs\n> var value = 42;\n> \n> \n> ```", true, 80);
        var code = lines.Single(line => line.Text.Contains("var value")); Assert.StartsWith("│ ", code.Text);
        Assert.Equal(2, code.Styles!.First().Start); Assert.Equal(TranscriptInlineStyle.Keyword, code.Styles.First().Style);
        var interior = lines.SkipWhile(line => !line.Text.Contains("var value")).Skip(1).TakeWhile(line => !line.Text.Contains("────────")).ToArray();
        Assert.Equal(2, interior.Length); Assert.All(interior, line => Assert.Equal("│ ", line.Text));
    }

    [Fact]
    public void Actual_code_cells_are_coloured_and_wrapping_preserves_source_characters()
    {
        const string markdown = "```cs\nvar s = \"text\"; return 42; // note\n```";
        var entry = new TranscriptRenderEntry("Assistant", "AI ", markdown, TAttribute.Make(Color.BrightMagenta, Color.Black), TAttribute.Make(Color.White, Color.Black), null, true);
        using var view = new TranscriptView { Width = 78, Height = 8 }; Application.Top.Add(view); Application.Top.LayoutSubviews(); view.SetEntries([entry]); view.SetTopRow(0); view.Redraw(view.Bounds);
        var body = TranscriptView.WrapEntries([entry], 78)[2];
        int Attribute(string token) => Application.Driver.Contents[2, body.Prefix.Length + body.Text.IndexOf(token, StringComparison.Ordinal), 1];
        Assert.Equal(TAttribute.Make(Color.BrightMagenta, Color.DarkGray).Value, Attribute("var"));
        Assert.Equal(TAttribute.Make(Color.BrightGreen, Color.DarkGray).Value, Attribute("text"));
        Assert.Equal(TAttribute.Make(Color.BrightYellow, Color.DarkGray).Value, Attribute("42"));
        Assert.Equal(TAttribute.Make(Color.BrightCyan, Color.DarkGray).Value, Attribute("// note"));
        var wrapped = TranscriptView.WrapEntries([entry], 10).Where(line => line.Prefix.Length > 0).ToArray();
        Assert.Contains("var s = \"text\"; return 42; // note", string.Concat(wrapped.Select(line => line.Text)));
        foreach (var theme in CliTheme.AvailableNames)
        {
            CliTheme.Apply(theme);
            foreach (var style in new[] { TranscriptInlineStyle.Keyword, TranscriptInlineStyle.String, TranscriptInlineStyle.Number, TranscriptInlineStyle.Comment, TranscriptInlineStyle.Property, TranscriptInlineStyle.Added, TranscriptInlineStyle.Removed })
            {
                var attribute = TranscriptView.InlineAttribute(TranscriptView.TranscriptBackgroundAttribute, style);
                Assert.NotEqual(attribute.Foreground, attribute.Background);
            }
        }
    }
}
