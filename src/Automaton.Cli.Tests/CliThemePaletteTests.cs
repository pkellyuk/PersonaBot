using Automaton.Cli.Shell;
using Automaton.Cli.Pages;
using Automaton.Cli.Widgets;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class CliThemePaletteTests : IDisposable
{
    public CliThemePaletteTests() => Tui.Init(new FakeDriver());
    public void Dispose() { CliTheme.ColorMode = CliTerminalColorMode.Sixteen; CliTheme.Apply("Default"); Tui.Shutdown(); }

    [Fact]
    public void Grape_uses_the_desktop_plum_surfaces_and_role_colours()
    {
        var palette = CliThemePalette.For("Grape");
        Assert.Equal("#140F1F", palette["BackgroundPrimary"]);
        Assert.Equal("#1D1430", palette["BackgroundSecondary"]);
        Assert.Equal("#281C3F", palette["BackgroundTertiary"]);
        Assert.Equal("#120C1B", palette["BackgroundInput"]);
        Assert.Equal("#221736", palette["BackgroundDialog"]);
        Assert.Equal("#261A38", palette["AssistantMessageBackground"]);
        Assert.Equal("#7C3AED", palette["UserMessageBackground"]);
        Assert.Equal("#FAF5FF", palette.Foreground(97, 45));
    }

    [Fact]
    public void Every_named_palette_has_distinct_surfaces_and_is_reloaded_on_theme_change()
    {
        CliTheme.ColorMode = CliTerminalColorMode.TrueColor;
        foreach (var name in CliTheme.AvailableNames)
        {
            var palette = CliThemePalette.For(name);
            Assert.NotEqual(palette["BackgroundPrimary"], palette["BackgroundSecondary"]);
            Assert.NotEqual(palette["BackgroundPrimary"], palette["BackgroundDialog"]);
            CliTheme.Apply(name);
            Assert.True(CliTheme.UsesExtendedPalette);
            Assert.Equal(Color.Cyan, Colors.Base.Normal.Background);
            Assert.Equal(Color.Gray, ChatPage.TextAreaScheme.Normal.Background);
            Assert.Equal(ChatPage.TextAreaScheme.Normal.Background, ChatPage.TextAreaScheme.Focus.Background);
            Assert.Equal(Color.DarkGray, Colors.Dialog.Normal.Background);
            Assert.Equal(Color.Black, ChatPage.TranscriptScheme.Normal.Background);
        }
        CliTheme.ColorMode = CliTerminalColorMode.Sixteen;
        CliTheme.Apply("Default"); Assert.False(CliTheme.UsesExtendedPalette);
    }

    [Theory]
    [InlineData("Default", "#0B1020", "#121A2B", "#0F172A", "#162033")]
    [InlineData("Dark", "#0B1020", "#121A2B", "#0F172A", "#162033")]
    [InlineData("Light", "#F6F8FC", "#EEF2F8", "#FFFFFF", "#F3F6FB")]
    [InlineData("Sunshine", "#FFF7D6", "#FFEDB3", "#FFFBEA", "#FFEFC0")]
    [InlineData("Grape", "#140F1F", "#1D1430", "#120C1B", "#221736")]
    [InlineData("Rose", "#FFF4F7", "#FFE8EF", "#FFFDFE", "#FFEFF5")]
    [InlineData("Forest", "#0E1A14", "#13231B", "#0B1511", "#173025")]
    [InlineData("Ocean", "#081823", "#0C2230", "#07131D", "#11283A")]
    [InlineData("Ember", "#1A0F0B", "#24150F", "#150C08", "#2D1A12")]
    [InlineData("Mint", "#F0FFF9", "#DFFBF0", "#FFFFFF", "#E9FBF3")]
    [InlineData("Slate", "#111827", "#1A2435", "#0F172A", "#1D293B")]
    [InlineData("Sakura", "#FFF8FB", "#FDEEF4", "#FFFFFF", "#FFF2F7")]
    [InlineData("Midnight", "#050816", "#0A1022", "#040814", "#101833")]
    public void Each_theme_emits_its_own_desktop_backgrounds_including_light_and_default(
        string name, string canvas, string panel, string input, string dialog)
    {
        CliTheme.ColorMode = CliTerminalColorMode.TrueColor; CliTheme.Apply(name);
        var palette = CliThemePalette.For(name);
        Assert.Equal(canvas, palette["BackgroundPrimary"]);
        Assert.Equal(panel, palette["BackgroundSecondary"]);
        Assert.Equal(input, palette["BackgroundInput"]);
        Assert.Equal(dialog, palette["BackgroundDialog"]);
        var output = new StringWriter();
        var writer = new CliTerminalThemeOutput.PaletteWriter(output, palette, CliTheme.ColorMode);
        writer.Write("\u001b[40;97mCanvas\u001b[46;97mPanel\u001b[47;97mInput\u001b[100;97mDialog");
        foreach (var color in new[] { canvas, panel, input, dialog })
            Assert.Contains("\u001b[" + CliThemePalette.Sgr(color, false, CliTerminalColorMode.TrueColor) + ";", output.ToString());
        Assert.True(CliTheme.UsesExtendedPalette);
    }

    [Theory]
    [InlineData(true, null, null, null, null, CliTerminalColorMode.TrueColor)]
    [InlineData(false, "truecolor", "xterm", null, null, CliTerminalColorMode.TrueColor)]
    [InlineData(false, null, "xterm-256color", null, null, CliTerminalColorMode.Indexed)]
    [InlineData(false, null, "vt100", null, null, CliTerminalColorMode.Sixteen)]
    [InlineData(true, "truecolor", "dumb", null, null, CliTerminalColorMode.Sixteen)]
    [InlineData(true, null, null, "", null, CliTerminalColorMode.Sixteen)]
    [InlineData(true, null, null, null, "16", CliTerminalColorMode.Sixteen)]
    [InlineData(true, "truecolor", null, null, "256", CliTerminalColorMode.Indexed)]
    public void Colour_capability_keeps_a_limited_terminal_fallback(bool windows, string? colorTerm, string? term,
        string? noColor, string? preference, object expected)
        => Assert.Equal((CliTerminalColorMode)expected, CliTerminalThemeOutput.Detect(windows, colorTerm, term, noColor, preference));

    [Fact]
    public void Screen_writer_translates_only_the_pinned_drivers_complete_colour_pairs()
    {
        var output = new StringWriter();
        var writer = new CliTerminalThemeOutput.PaletteWriter(output, CliThemePalette.For("Grape"), CliTerminalColorMode.TrueColor);
        writer.Write("\u001b[2;3H\u001b[40;97mGrape α 😀\u001b[0m\u001b[48;2;1;2;3m");
        Assert.Equal("\u001b[2;3H\u001b[48;2;20;15;31;38;2;246;238;255mGrape α 😀\u001b[0m\u001b[48;2;1;2;3m", output.ToString());
        writer.Write("\u001b[45;97mSelected");
        Assert.EndsWith("\u001b[48;2;124;58;237;38;2;250;245;255mSelected", output.ToString());
    }

    [Fact]
    public void Indexed_writer_uses_the_standard_256_colour_cube_without_terminal_palette_mutation()
    {
        var output = new StringWriter();
        var writer = new CliTerminalThemeOutput.PaletteWriter(output, CliThemePalette.For("Grape"), CliTerminalColorMode.Indexed);
        writer.Write("\u001b[40;97mText");
        Assert.Contains("\u001b[48;5;", output.ToString()); Assert.Contains(";38;5;", output.ToString());
        Assert.DoesNotContain("\u001b]", output.ToString());
    }

    [Fact]
    public void Output_adapter_follows_theme_changes_and_restores_the_callers_writer_without_closing_it()
    {
        var previous = Console.Out;
        var output = new StringWriter();
        Console.SetOut(output);
        var caller = Console.Out;
        try
        {
            using (var adapter = new CliTerminalThemeOutput())
            {
                CliTheme.ColorMode = CliTerminalColorMode.TrueColor;
                CliTheme.Apply("Grape"); Console.Write("\u001b[40;97mGrape");
                CliTheme.Apply("Forest"); Console.Write("\u001b[40;97mForest");
                CliTheme.ColorMode = CliTerminalColorMode.Sixteen;
                Console.Write("\u001b[40;97mFallback");
                // NetDriver closes Console.Out at shutdown. The adapter restores
                // the caller's writer rather than taking ownership of it.
                Console.Out.Close();
            }
            Assert.Same(caller, Console.Out);
            output.Write("Still open");
            Assert.Contains("48;2;20;15;31", output.ToString());
            Assert.Contains("48;2;14;26;20", output.ToString());
            Assert.EndsWith("\u001b[40;97mFallbackStill open", output.ToString());
        }
        finally { Console.SetOut(previous); }
    }

    [Fact]
    public void Composer_renders_the_input_surface_including_blank_cells_and_rethemes_existing_text()
    {
        CliTheme.ColorMode = CliTerminalColorMode.TrueColor;
        CliTheme.Apply("Grape");
        using var composer = new ComposerView { Frame = new Rect(0, 0, 20, 3), ColorScheme = ChatPage.TextAreaScheme };
        Tui.Top.Add(composer); composer.SetText("A message", true); composer.SetFocus();
        composer.Redraw(composer.Bounds);
        Assert.Equal((int)ChatPage.TextAreaScheme.Normal, Tui.Driver.Contents[0, 0, 1]);
        Assert.Equal((int)ChatPage.TextAreaScheme.Normal, Tui.Driver.Contents[1, 10, 1]);
        CliTheme.Apply("Rose"); composer.Redraw(composer.Bounds);
        Assert.Equal((int)ChatPage.TextAreaScheme.Normal, Tui.Driver.Contents[0, 1, 1]);
        Assert.Equal(Color.Gray, ChatPage.TextAreaScheme.Normal.Background);
    }
}
