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
}
