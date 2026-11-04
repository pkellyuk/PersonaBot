using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Terminal.Gui;
using Xunit;
using TAttribute = Terminal.Gui.Attribute;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class TranscriptPresentationTests : IDisposable
{
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    public TranscriptPresentationTests() { Application.Init(new FakeDriver()); SynchronizationContext.SetSynchronizationContext(_context); }
    public void Dispose() { Application.Shutdown(); SynchronizationContext.SetSynchronizationContext(_context); }

    private static IReadOnlyList<TranscriptTextLine> Format(string text, int width = 80) => TranscriptMarkdown.Format(text, true, width);
    private static string Text(string text, int width = 80) => string.Join('\n', Format(text, width).Select(line => line.Text));
    private static TranscriptRenderEntry Entry(string text, string role = "Assistant", string? toggle = null) =>
        new(role, "AI ", text, TAttribute.Make(Color.BrightMagenta, Color.Black), TAttribute.Make(Color.White, Color.Black), toggle, true);

    [Theory]
    [InlineData(Key.A)]
    [InlineData(Key.C)]
    public void TranscriptClipboard_shortcuts_accept_native_control_modifier_bits(Key letter)
    {
        Assert.IsType<FakeDriver.FakeClipboard>(Application.Driver.Clipboard);
        using var view = new TranscriptView { Frame = new Rect(0, 0, 80, 10) };
        view.SetEntries([Entry("Clipboard transcript α 😀")]);
        view.SelectAll(); view.CopySelection();
        Assert.True(Clipboard.TryGetClipboardData(out var expected)); Assert.NotEmpty(expected);
        if (letter == Key.A) view.ClearSelection();
        Assert.True(Clipboard.TrySetClipboardData("sentinel"));
        var args = new View.KeyEventEventArgs(new(letter | Key.CtrlMask, new KeyModifiers { Ctrl = true }));
        var handled = typeof(ChatPage).GetMethod("TryHandleTranscriptClipboardShortcut", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [args, view]);
        Assert.Equal(true, handled); Assert.True(args.Handled); Assert.True(view.HasSelection);
        if (letter == Key.C) { Assert.True(Clipboard.TryGetClipboardData(out var copied)); Assert.Equal(expected, copied); }
    }

    [Theory]
    [InlineData(80, 30, 50, 10)]
    [InlineData(80, 30, 80, 10)]
    [InlineData(30, 10, 80, 20)]
    public void Resize_keeps_the_latest_reply_visible_when_the_reader_followed_the_end(int width, int height, int nextWidth, int nextHeight)
    {
        using var view = new TranscriptView { Frame = new Rect(0, 0, width, height) };
        view.SetEntries([Entry(string.Join('\n', Enumerable.Range(0, 20).Select(i => "Line " + i + " with enough text to reflow at narrow widths.")))]);
        view.MoveToEnd();
        view.Frame = new Rect(0, 0, nextWidth, nextHeight);
        Assert.Equal(Math.Max(view.TotalLineCount - nextHeight, 0), view.TopRow);
        Assert.True(view.IsScrolledToEnd());
    }

    [Theory]
    [InlineData(40, 8)]
    [InlineData(80, 15)]
    public void Resize_does_not_force_a_reader_of_older_messages_to_the_latest_reply(int nextWidth, int nextHeight)
    {
        using var view = new TranscriptView { Frame = new Rect(0, 0, 60, 10) };
        view.SetEntries([Entry(string.Join("\n\n", Enumerable.Range(0, 60).Select(i => "Earlier message " + i)))]);
        view.SetTopRow(7);
        view.Frame = new Rect(0, 0, nextWidth, nextHeight);
        _ = view.TotalLineCount;
        Assert.Equal(7, view.TopRow); Assert.False(view.IsScrolledToEnd());
    }

    [Fact]
    public void Paragraphs_headings_emphasis_quotes_and_nested_lists_have_readable_structure()
    {
        var source = "# Summary\n\nFirst **important** paragraph with `code`.\n\nSecond paragraph.\n\n> Quoted reply\n\n3. Third\n4. Fourth\n   - Nested item";
        var lines = Format(source);
        Assert.Equal(TranscriptLineKind.Heading, lines[0].Kind);
        var text = Text(source);
        Assert.Contains("Summary\n\nFirst important paragraph with code.\n\nSecond paragraph.", text);
        Assert.Contains("│ Quoted reply", text);
        Assert.Contains("3. Third", text); Assert.Contains("4. Fourth", text); Assert.Contains("   • Nested item", text);
    }

    [Fact]
    public void Code_preserves_indentation_blank_lines_trailing_spaces_and_unclosed_streaming_fences()
    {
        const string code = "```csharp\nif (ready) {\n    Run();  \n\n    Again();\n}\n```";
        var lines = Format(code);
        Assert.Contains(lines, line => line.Text == "    Run();  " && line.Kind == TranscriptLineKind.Code);
        Assert.Contains(lines, line => line.Text == "" && line.Kind == TranscriptLineKind.Code);
        Assert.Contains("    Again();", Text(code));
        Assert.Contains(Format("```csharp\n    still_streaming()"), line => line.Text == "    still_streaming()" && line.Kind == TranscriptLineKind.Code);
    }

    [Fact]
    public void Links_images_escapes_and_entities_keep_their_meaning_without_executing_markup()
    {
        var text = Text("[Docs](https://example.test/docs) ![Diagram](image.png) &amp; \\*literal\\* <b>safe</b>");
        Assert.Contains("Docs (https://example.test/docs)", text);
        Assert.Contains("[Image: Diagram] (image.png)", text);
        Assert.Contains("& *literal* <b>safe</b>", text);
    }

    [Fact]
    public void Narrow_tables_keep_every_cell_with_column_labels_instead_of_clipping()
    {
        const string table = "| Name | Result |\n| --- | --- |\n| DESKTOP-DEMO | Complete result |\n| Local | Ready |";
        var wide = Text(table, 80); Assert.Contains("DESKTOP-DEMO", wide); Assert.Contains('┼', wide);
        var narrow = Text(table, 15); Assert.Contains("Name: DESKTOP-DEMO", narrow); Assert.Contains("Result: Complete result", narrow);
        Assert.Contains("Name: Local", narrow); Assert.Contains("Result: Ready", narrow);
    }

    [Fact]
    public void Terminal_controls_cannot_become_output_instructions_and_plain_user_text_stays_literal()
    {
        var formatted = TranscriptMarkdown.Format("**literal**\n\u001b[31m\u0007\u009b\ttext", false, 80);
        Assert.Equal("**literal**", formatted[0].Text);
        Assert.DoesNotContain('\u001b', formatted[1].Text); Assert.DoesNotContain('\u0007', formatted[1].Text); Assert.DoesNotContain('\u009b', formatted[1].Text);
        Assert.EndsWith("    text", formatted[1].Text);
    }

    [Fact]
    public void Structured_tool_output_is_indented_and_invalid_json_stays_literal()
    {
        var json = TranscriptMarkdown.FormatTool("Result: {\"files\":[\"a.cs\",\"b.cs\"],\"ok\":true}", 80);
        Assert.Equal("Result:", json[0].Text);
        Assert.Contains(json, line => line.Text == "    \"a.cs\"," && line.Kind == TranscriptLineKind.Code);
        Assert.Contains(json, line => line.Text.Contains("\"ok\": true"));
        Assert.Equal("Result: {not JSON}", Assert.Single(TranscriptMarkdown.FormatTool("Result: {not JSON}", 80)).Text);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(30)]
    public void Wrapped_code_keeps_all_spaces_and_unicode_uses_terminal_cell_width(int width)
    {
        const string source = "    界界 😀 e\u0301 end  ";
        var wrapped = TranscriptView.WrapEntries([Entry("```\n" + source + "\n```")], width);
        var code = wrapped.Where(line => line.Text.Contains("界") || line.Text.Contains("😀") || line.Text.Contains("end") || line.Text.Contains("e\u0301") || line.Text.All(ch => ch == ' ')).ToArray();
        Assert.Equal(source, string.Concat(code.Select(line => line.Text)));
        Assert.All(wrapped.Where(line => line.Prefix.Length > 0), line =>
        {
            var cells = (line.Prefix + line.Text).EnumerateRunes().Sum(rune => Math.Max(0, global::System.Rune.ColumnWidth(new global::System.Rune((uint)rune.Value))));
            Assert.True(cells <= width, $"{cells} cells exceed {width}: {line.Text}");
        });
    }

    [Fact]
    public void Adjacent_messages_have_separate_role_headers_and_keyboard_rollups_work()
    {
        using var view = new TranscriptView { Width = 60, Height = 10, CanFocus = true };
        Application.Top.Add(view); Application.Top.LayoutSubviews(); view.SetFocus();
        view.SetEntries([Entry("[+] Two tool results", "Tool", "group"), Entry("Second message")]);
        string? toggled = null; view.ToggleEntryRequested = id => { toggled = id; return true; };
        Assert.True(view.ProcessKey(new(Key.Enter, new()))); Assert.Equal("group", toggled);
        toggled = null; Assert.True(view.ProcessKey(new(Key.CursorDown, new())));
        Assert.True(view.ProcessKey(new(Key.Enter, new()))); Assert.Equal("group", toggled);
        var wrapped = TranscriptView.WrapEntries([Entry("one"), Entry("two")], 50);
        Assert.Equal(2, wrapped.Count(line => line.Text == " Assistant"));
        Assert.All(wrapped.Where(line => line.Text == " Assistant"), line => Assert.Equal(Color.Magenta, line.TextAttribute.Background));
    }

    [Fact]
    public void Streaming_format_cache_reuses_current_messages_and_releases_replaced_entries_and_widths()
    {
        using var view = new TranscriptView { Width = 60, Height = 10 };
        Application.Top.Add(view); Application.Top.LayoutSubviews();
        var entries = Enumerable.Range(0, 100).Select(i => Entry($"# Message {i}\n\nParagraph.")).ToArray();
        view.SetEntries(entries);
        var cacheField = typeof(TranscriptView).GetField("_formatCache", BindingFlags.Instance | BindingFlags.NonPublic)!;
        System.Collections.IDictionary Cache() => (System.Collections.IDictionary)cacheField.GetValue(view)!;
        var first = Cache(); Assert.Equal(100, first.Count);
        var retained = first.Values.Cast<object>().First();
        view.SetEntries(entries.Take(50).ToArray());
        Assert.Equal(50, Cache().Count); Assert.Contains(Cache().Values.Cast<object>(), value => ReferenceEquals(value, retained));
        view.Width = 30; Application.Top.LayoutSubviews(); _ = view.TotalLineCount;
        Assert.Equal(50, Cache().Count);
        Assert.DoesNotContain(Cache().Values.Cast<object>(), value => ReferenceEquals(value, retained));
        view.SetEntries([]); Assert.Empty(Cache());
    }

    [Theory]
    [InlineData("Grape")]
    [InlineData("Light")]
    public void Actual_chat_roles_have_six_distinct_header_bands_and_readable_bodies(string theme)
    {
        using var shell = new AppShell(); shell.InitializeUi(); CliTheme.Apply(theme);
        shell.Chat.AddUserMessage("User text"); shell.Chat.AddAssistantMessage("Assistant text");
        shell.Chat.AddThinkingMessage("Reasoning text"); shell.Chat.AddToolMessage("Tool text");
        shell.Chat.AddSystemMessage("System text"); shell.Chat.AddErrorMessage("Error text");
        for (var i = 0; i < 6; i++) Application.MainLoop.MainIteration();
        var view = Find(shell.Chat.Root).OfType<TranscriptView>().Single();
        var entries = ((IEnumerable<TranscriptRenderEntry>)typeof(TranscriptView).GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!).ToArray();
        Assert.Equal(6, entries.Length);
        var headers = entries.Select(entry => TranscriptView.WrapEntries([entry], 60)[0]).ToArray();
        Assert.Equal(6, headers.Select(header => header.TextAttribute.Background).Distinct().Count());
        Assert.All(headers, header => Assert.NotEqual(header.TextAttribute.Foreground, header.TextAttribute.Background));
        Assert.All(entries, entry => Assert.NotEqual(entry.TextAttribute.Foreground, entry.TextAttribute.Background));
    }

    [Fact]
    public void Chat_retains_message_boundaries_and_blank_lines_through_stream_commit_and_copy()
    {
        using var shell = new AppShell(); shell.InitializeUi();
        const string first = "First paragraph.\n\n```cs\n    Run();\n```";
        shell.Chat.AddAssistantMessage(first);
        shell.Chat.AddAssistantMessage("Second message.");
        for (var i = 0; i < 6; i++) Application.MainLoop.MainIteration();
        var view = Find(shell.Chat.Root).OfType<TranscriptView>().Single();
        var entries = ((IEnumerable<TranscriptRenderEntry>)typeof(TranscriptView).GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!).Where(entry => entry.Role == "Assistant").ToArray();
        Assert.Equal(2, entries.Length); Assert.Equal(first, entries[0].Text); Assert.Equal("Second message.", entries[1].Text);
        view.CopyAll(); Assert.True(Clipboard.TryGetClipboardData(out var copied)); Assert.Contains(first, copied);
        const string streamed = "# Streamed\n\nParagraph.\n\n```\n    code\n```";
        shell.Chat.BeginAssistantStream(); shell.Chat.AppendAssistantStream(streamed);
        typeof(Automaton.Cli.Pages.ChatPage).GetMethod("UpdateUi", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(shell.Chat, [false]);
        for (var i = 0; i < 6; i++) Application.MainLoop.MainIteration();
        var before = ((IEnumerable<TranscriptRenderEntry>)typeof(TranscriptView).GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!).Last();
        Assert.Equal(streamed, before.Text);
        shell.Chat.CommitAssistantStream(null);
        for (var i = 0; i < 6; i++) Application.MainLoop.MainIteration();
        var after = ((IEnumerable<TranscriptRenderEntry>)typeof(TranscriptView).GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!).Last();
        Assert.Equal(before.Text, after.Text);
        Assert.Equal(TranscriptView.WrapEntries([before], 40), TranscriptView.WrapEntries([after], 40));
    }

    private static IEnumerable<View> Find(View view)
    {
        foreach (var child in view.Subviews) { yield return child; foreach (var nested in Find(child)) yield return nested; }
    }
}
