using Automaton.Cli.Shell;
using Terminal.Gui;
using TuiApplication = Terminal.Gui.Application;
using Xunit;

namespace Automaton.Cli.Tests;

/// <summary>
/// Tests for the Phase 4 theme pass (<see cref="CliTheme"/>): config theme-name
/// classification matches the desktop's <c>ThemeColors.FromName</c>, and the
/// gui.cs Colors.* globals are re-painted for the light/dark/default palettes.
/// Driven headlessly with Terminal.Gui's FakeDriver like the AppShell tests.
/// Shared with AppShellTests in the "Tui" collection because both mutate the
/// process-global gui.cs state (Init/Shutdown + Colors.*).
/// </summary>
[Collection("Tui")]
public sealed class CliThemeTests : IDisposable
{
    [Fact]
    public void Dialog_reading_surface_stays_readable_when_focused_and_rethemes_in_place()
    {
        var scheme = CliTheme.DialogTextScheme;
        foreach (var theme in CliTheme.AvailableNames)
        {
            CliTheme.Apply(theme);
            Assert.Same(scheme, CliTheme.DialogTextScheme);
            Assert.Equal(Colors.Dialog.Normal, scheme.Normal);
            Assert.Equal(scheme.Normal, scheme.Focus);
            Assert.NotEqual(scheme.Focus.Foreground, scheme.Focus.Background);
        }
    }
    public CliThemeTests()
    {
        TuiApplication.Init(new FakeDriver());
    }

    public void Dispose()
    {
        TuiApplication.Shutdown();
    }

    [Theory]
    [InlineData("Light", "Light", true)]
    [InlineData("light", "Light", true)]
    [InlineData("Sunshine", "Sunshine", true)]
    [InlineData("Rose", "Rose", true)]
    [InlineData("Mint", "Mint", true)]
    [InlineData("Sakura", "Sakura", true)]
    [InlineData("Dark", "Dark", false)]
    [InlineData("Grape", "Grape", false)]
    [InlineData("Forest", "Forest", false)]
    [InlineData("Ocean", "Ocean", false)]
    [InlineData("Ember", "Ember", false)]
    [InlineData("Slate", "Slate", false)]
    [InlineData("Midnight", "Midnight", false)]
    [InlineData("Default", "Default", false)]
    [InlineData("", "Default", false)]
    [InlineData("unknown-theme", "Default", false)]
    [InlineData(null, "Default", false)]
    public void Apply_ClassifiesThemeNames(string? name, string expectedName, bool expectedLight)
    {
        CliTheme.Apply(name);

        Assert.Equal(expectedName, CliTheme.Name);
        Assert.Equal(expectedLight, CliTheme.IsLight);
    }

    [Fact]
    public void Apply_Light_SwapsBaseSchemeToDarkOnLight()
    {
        CliTheme.Apply("Light");

        Assert.Equal(Color.Black, Colors.Base.Normal.Foreground);
        Assert.Equal(Color.White, Colors.Base.Normal.Background);
    }

    [Fact]
    public void Apply_Dark_UsesLightOnBlack()
    {
        CliTheme.Apply("Dark");

        Assert.Equal(Color.White, Colors.Base.Normal.Foreground);
        Assert.Equal(Color.Black, Colors.Base.Normal.Background);
    }

    [Fact]
    public void Apply_Default_RestoresAmberGreenIdentity()
    {
        CliTheme.Apply("Default");

        Assert.Equal(Color.BrightGreen, Colors.Base.Normal.Foreground);
        Assert.Equal(Color.Black, Colors.Base.Normal.Background);
        Assert.Equal(Color.BrightYellow, Colors.TopLevel.Normal.Foreground);
    }

    [Fact]
    public void Apply_IsIdempotent_AndReappliesInPlace()
    {
        // The same Colors.Base instance is mutated each time, so views that
        // captured it re-theme without a view-tree walk.
        var captured = Colors.Base;

        CliTheme.Apply("Light");
        Assert.Same(captured, Colors.Base);
        Assert.Equal(Color.Black, Colors.Base.Normal.Foreground);

        CliTheme.Apply("Dark");
        Assert.Same(captured, Colors.Base);
        Assert.Equal(Color.White, Colors.Base.Normal.Foreground);
    }
}
