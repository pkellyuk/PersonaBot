using System.Reflection;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Terminal.Gui;
using Xunit;
using TAttribute = Terminal.Gui.Attribute;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class TranscriptInlineTests : IDisposable
{
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    public TranscriptInlineTests() { Application.Init(new FakeDriver()); CliTheme.Apply("Grape"); SynchronizationContext.SetSynchronizationContext(_context); }
    public void Dispose() { Application.Shutdown(); SynchronizationContext.SetSynchronizationContext(_context); }
    private static TranscriptRenderEntry Entry(string text) => new("Assistant", "AI ", text,
        TAttribute.Make(Color.BrightMagenta, Color.Black), TAttribute.Make(Color.White, Color.Black), null, true);
    private static TranscriptInlineStyle StyleAt(TranscriptTextLine line, string token)
    {
        var index = line.Text.IndexOf(token, StringComparison.Ordinal); Assert.True(index >= 0);
        return line.Styles?.FirstOrDefault(span => span.Start <= index && span.Start + span.Length > index).Style ?? TranscriptInlineStyle.None;
    }

    [Fact]
    public void Nested_emphasis_code_and_links_retain_combined_styles_without_markdown_delimiters()
    {
        var line = TranscriptMarkdown.Format("plain **strong *both*** *soft* `code` [**Docs**](https://example.test)", true, 100).First();
        Assert.DoesNotContain('*', line.Text); Assert.DoesNotContain('`', line.Text);
        Assert.Equal(TranscriptInlineStyle.Strong, StyleAt(line, "strong"));
        Assert.Equal(TranscriptInlineStyle.Strong | TranscriptInlineStyle.Emphasis, StyleAt(line, "both"));
        Assert.Equal(TranscriptInlineStyle.Emphasis, StyleAt(line, "soft")); Assert.Equal(TranscriptInlineStyle.Code, StyleAt(line, "code"));
        Assert.Equal(TranscriptInlineStyle.Link | TranscriptInlineStyle.Strong, StyleAt(line, "Docs"));
        Assert.Equal(TranscriptInlineStyle.Link, StyleAt(line, "https://example.test")); Assert.Equal(TranscriptInlineStyle.None, StyleAt(line, "plain"));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(23)]
    public void Styles_follow_unicode_text_and_offsets_through_every_wrap(int width)
    {
        var lines = TranscriptView.WrapEntries([Entry("alpha **界😀e\u0301LongWord** tail `call(x)` [link](https://example.test)")], width).Where(line => line.Prefix.Length > 0).ToArray();
        string Styled(TranscriptInlineStyle style) => string.Concat(lines.SelectMany(line => (line.Styles ?? [])
            .Where(span => span.Style.HasFlag(style)).Select(span => line.Text.Substring(span.Start, span.Length))));
        Assert.Equal("界😀e\u0301LongWord", Styled(TranscriptInlineStyle.Strong));
        Assert.Equal("call(x)", Styled(TranscriptInlineStyle.Code)); Assert.Contains("https://example.test", Styled(TranscriptInlineStyle.Link));
        foreach (var line in lines)
        foreach (var span in line.Styles ?? [])
        {
            Assert.InRange(span.Start, 0, line.Text.Length - 1); Assert.InRange(span.Length, 1, line.Text.Length - span.Start);
            Assert.False(char.IsLowSurrogate(line.Text[span.Start])); Assert.False(char.IsHighSurrogate(line.Text[span.Start + span.Length - 1]));
        }
    }

    [Fact]
    public void Styles_survive_nested_list_quote_prefixes_and_hard_line_breaks()
    {
        var lines = TranscriptMarkdown.Format("> - **界😀** then *soft*\n>   - `nested`\n\n**first  \nsecond**", true, 80);
        var wide = lines.Single(line => line.Text.Contains("界😀")); Assert.StartsWith("│ • ", wide.Text);
        Assert.Equal(TranscriptInlineStyle.Strong, StyleAt(wide, "界😀")); Assert.True(wide.Styles!.First().Start >= 4);
        Assert.Equal(TranscriptInlineStyle.Code, StyleAt(lines.Single(line => line.Text.Contains("nested")), "nested"));
        Assert.Equal(TranscriptInlineStyle.Strong, StyleAt(lines.Single(line => line.Text == "first"), "first"));
        Assert.Equal(TranscriptInlineStyle.Strong, StyleAt(lines.Single(line => line.Text == "second"), "second"));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(80)]
    public void Styled_tables_keep_styles_in_both_aligned_and_narrow_record_layouts(int width)
    {
        var lines = TranscriptMarkdown.Format("| **Name** | Value |\n| --- | --- |\n| 界 | `42` |\n| abc | *ready* |", true, width);
        var code = lines.Single(line => line.Text.Contains("42")); Assert.Equal(TranscriptInlineStyle.Code, StyleAt(code, "42"));
        Assert.Equal(TranscriptInlineStyle.Emphasis, StyleAt(lines.Single(line => line.Text.Contains("ready")), "ready"));
        if (width == 80)
        {
            var data = lines.Where(line => line.Kind == TranscriptLineKind.Table).ToArray();
            int Column(string text) => text[..text.IndexOf('│')].EnumerateRunes().Sum(rune => Math.Max(0, global::System.Rune.ColumnWidth(new global::System.Rune((uint)rune.Value))));
            Assert.Equal(Column(data[0].Text), Column(data[1].Text));
        }
        else Assert.Contains(lines, line => line.Text.StartsWith("Name:") && StyleAt(line, "Name") == TranscriptInlineStyle.Strong);
    }

    [Fact]
    public void Decoded_entities_and_link_text_are_sanitized_after_markdown_decoding()
    {
        var lines = TranscriptMarkdown.Format("**safe&#27;&#x9b;&Tab;text** [&#27;label](https://example.test)\n\n| A |\n| - |\n| &#27; |", true, 80);
        Assert.All(lines, line => Assert.DoesNotContain(line.Text, character => char.IsControl(character)));
        var plain = TranscriptMarkdown.Format("**literal** and `literal`", false, 80).Single();
        Assert.Null(plain.Styles); Assert.Equal("**literal** and `literal`", plain.Text);
    }

    [Fact]
    public void Actual_terminal_cells_receive_distinct_inline_colours_and_selection_overrides_them()
    {
        using var view = new TranscriptView { Width = 78, Height = 5 }; Application.Top.Add(view); Application.Top.LayoutSubviews();
        view.SetEntries([Entry("plain **strong** *soft* `code` [link](https://example.test)")]);
        view.SetTopRow(0); view.Redraw(view.Bounds);
        var body = TranscriptView.WrapEntries([Entry("plain **strong** *soft* `code` [link](https://example.test)")], 78)[1];
        int Cell(string token) => body.Prefix.Length + body.Text.IndexOf(token, StringComparison.Ordinal);
        int Attribute(string token) => Application.Driver.Contents[1, Cell(token), 1];
        Assert.Equal(TAttribute.Make(Color.White, Color.Black).Value, Attribute("plain"));
        Assert.Equal(TAttribute.Make(Color.BrightMagenta, Color.Black).Value, Attribute("strong"));
        Assert.Equal(TAttribute.Make(Color.BrightCyan, Color.Black).Value, Attribute("soft"));
        Assert.Equal(TAttribute.Make(Color.BrightYellow, Color.DarkGray).Value, Attribute("code"));
        Assert.Equal(TAttribute.Make(Color.BrightBlue, Color.Black).Value, Attribute("link"));
        view.MouseEvent(new MouseEvent { X = Cell("strong"), Y = 1, Flags = MouseFlags.Button1Pressed });
        view.MouseEvent(new MouseEvent { X = Cell("strong") + 6, Y = 1, Flags = MouseFlags.ReportMousePosition | MouseFlags.Button1Pressed });
        view.MouseEvent(new MouseEvent { X = Cell("strong") + 6, Y = 1, Flags = MouseFlags.Button1Released }); view.Redraw(view.Bounds);
        Assert.Equal(TAttribute.Make(Color.Black, Color.Gray).Value, Attribute("strong"));
        var selected = (string)typeof(TranscriptView).GetMethod("GetSelectedText", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(view, null)!;
        Assert.Equal("strong", selected);
    }

    [Fact]
    public void Inline_palettes_stay_readable_for_every_named_theme_and_do_not_modify_copy_source()
    {
        foreach (var theme in CliTheme.AvailableNames)
        {
            CliTheme.Apply(theme);
            var normal = TranscriptView.TranscriptBackgroundAttribute;
            foreach (var style in new[] { TranscriptInlineStyle.Strong, TranscriptInlineStyle.Emphasis, TranscriptInlineStyle.Code, TranscriptInlineStyle.Link })
            {
                var attribute = TranscriptView.InlineAttribute(normal, style);
                Assert.NotEqual(attribute.Foreground, attribute.Background);
            }
        }
        var original = "**strong** and `literal code`";
        using var view = new TranscriptView { Width = 30, Height = 5 }; Application.Top.Add(view); Application.Top.LayoutSubviews(); view.SetEntries([Entry(original)]);
        var entries = (List<TranscriptRenderEntry>)typeof(TranscriptView).GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(view)!;
        Assert.Equal(original, Assert.Single(entries).Text);
        view.CopyAll(); Assert.True(Clipboard.TryGetClipboardData(out var copied)); Assert.Equal(original, copied);
    }

    [Fact]
    public void Completing_streamed_markup_updates_styles_and_commit_keeps_the_complete_source()
    {
        using var shell = new AppShell(); shell.InitializeUi();
        static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));
        var transcript = Find(shell.Chat.Root).OfType<TranscriptView>().Single();
        void Flush()
        {
            typeof(Automaton.Cli.Pages.ChatPage).GetMethod("UpdateUi", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(shell.Chat, [false]);
            for (var i = 0; i < 6; i++) Application.MainLoop.MainIteration();
            _ = transcript.TotalLineCount;
        }
        List<TranscriptView.WrappedTranscriptLine> Lines() => (List<TranscriptView.WrappedTranscriptLine>)typeof(TranscriptView)
            .GetField("_wrappedLines", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(transcript)!;
        shell.Chat.BeginAssistantStream(); shell.Chat.AppendAssistantStream("**bold"); Flush();
        Assert.DoesNotContain(Lines(), line => line.Styles?.Any(span => span.Style.HasFlag(TranscriptInlineStyle.Strong)) == true);
        shell.Chat.AppendAssistantStream("** and `code`"); Flush();
        Assert.Contains(Lines(), line => line.Styles?.Any(span => span.Style.HasFlag(TranscriptInlineStyle.Strong)) == true);
        Assert.Contains(Lines(), line => line.Styles?.Any(span => span.Style.HasFlag(TranscriptInlineStyle.Code)) == true);
        var before = Lines().Select(line => (line.Text, Styles: string.Join(";", line.Styles ?? []))).ToArray();
        shell.Chat.CommitAssistantStream(null); Flush();
        Assert.Equal(before, Lines().Select(line => (line.Text, Styles: string.Join(";", line.Styles ?? []))).ToArray());
        transcript.CopyAll(); Assert.True(Clipboard.TryGetClipboardData(out var copied)); Assert.Contains("**bold** and `code`", copied);
    }
}
