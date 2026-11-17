using System.Globalization;
using PersonaBot;
using Xunit;

[Collection(SessionCollection.Name)]
public sealed class AppearanceTests
{
    [Fact]
    public void ThemeChangesUpdateExistingBrushesAndPreserveIndependentStatusColours()
    {
        var page = UiAppearance.Brush("#0B1020");
        var status = UiAppearance.Brush("#34D399").Color;
        try
        {
            foreach (var theme in UiAppearance.Themes)
            {
                UiAppearance.Configure(theme.Id);
                Assert.Equal(Avalonia.Media.Color.Parse(theme.Page), page.Color);
                Assert.Equal(status, UiAppearance.Brush("#34D399").Color);
                Assert.NotEqual(UiAppearance.Brush("#F3F7FF").Color, page.Color);
            }
        }
        finally { UiAppearance.Configure("default"); }
    }

    [Fact]
    public void LanguagesUseResourcesEnglishFallbackAndPreserveProtocolNumberCulture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            Loc.Configure("de"); Assert.Equal("Einstellungen", Loc.Text("Settings"));
            Assert.Equal("A missing translation", Loc.Text("A missing translation"));
            Assert.Contains("4.096", Loc.Format("RAM: {0:N0} MB", 4096));
            Loc.Configure("fr"); Assert.Equal("Paramètres", Loc.Text("Settings"));
            Loc.Configure("es"); Assert.Equal("Ajustes", Loc.Text("Settings"));
            Assert.Same(before, CultureInfo.CurrentCulture);
            Loc.Configure("pseudo"); Assert.Contains("{0:N0}", Loc.Text("RAM: {0:N0} MB"));
            Assert.StartsWith("[", Loc.Format("RAM: {0:N0} MB", 4096));
        }
        finally { Loc.Configure("en"); }
    }
}
