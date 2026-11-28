using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private PersonaTheme _theme = PersonaThemes.All[0];
    private Color Canvas, Surface, Raised, Line, Ink, Muted, Accent, SelectedSurface, Amber, Danger, OnAccent;
    private Action _paintHeader = null!;

    private void LoadPalette(string? id)
    {
        _theme = PersonaThemes.Get(id);
        Canvas = Color.ParseColor(_theme.Page);
        Surface = Color.ParseColor(_theme.Card);
        Ink = Color.ParseColor(_theme.Ink);
        Muted = Color.ParseColor(_theme.Muted);
        Accent = Color.ParseColor(_theme.Accent);
        Raised = Mix(Surface, Accent, .12f);
        Line = Mix(Surface, Accent, .3f);
        SelectedSurface = Mix(Surface, Accent, .24f);
        Amber = _theme.Light ? Color.Rgb(130, 76, 12) : Color.Rgb(255, 189, 105);
        Danger = _theme.Light ? Color.Rgb(158, 46, 59) : Color.Rgb(255, 133, 140);
        OnAccent = _theme.Light ? Color.White : Canvas;
    }

    private View AppearanceSetting()
    {
        var select = ActionButton($"{_theme.Symbol} {Loc.Text(_theme.Name)}");
        select.ContentDescription = Loc.Format("Appearance theme, {0}", Loc.Text(_theme.Name));
        select.Click += (_, _) =>
        {
            using var chooser = Dialog();
            var themes = PersonaThemes.All.ToArray();
            chooser.SetTitle(Loc.Text("Appearance theme"));
            chooser.SetSingleChoiceItems(themes.Select(theme => $"{theme.Symbol} {Loc.Text(theme.Name)}").ToArray(),
                Array.IndexOf(themes, _theme), (sender, item) =>
                {
                    (sender as AlertDialog)?.Dismiss();
                    var theme = themes[item.Which];
                    if (theme == _theme) return;
                    _preferences.Edit()!.PutString("theme", theme.Id)!.Apply();
                    LoadPalette(theme.Id);
                    _paintHeader();
                    Show(Tab.Settings);
                });
            chooser.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
            chooser.Show();
        };
        return Card(Label(Loc.Text("Appearance"), 16, bold: true), select);
    }

    private AlertDialog.Builder Dialog() => new(this, _theme.Light
        ? global::Android.Resource.Style.ThemeMaterialLightDialogAlert : AndroidCompanion.Resource.Style.PersonaBotDialog);

    private void PaintSystemBars()
    {
        if (Window is not { } window) return;
#pragma warning disable CS0618 // Android 8 and 9 use the legacy system bar appearance flags.
        window.SetBackgroundDrawable(new ColorDrawable(Canvas));
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
            window.SetStatusBarColor(Canvas);
            window.SetNavigationBarColor(Canvas);
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            const int lightSystemBars = 8 | 16;
            window.InsetsController?.SetSystemBarsAppearance(_theme.Light ? lightSystemBars : 0, lightSystemBars);
        }
        else if (window.DecorView is { } decor)
        {
            const SystemUiFlags bars = SystemUiFlags.LightStatusBar | SystemUiFlags.LightNavigationBar;
            var existing = (SystemUiFlags)decor.SystemUiVisibility;
            decor.SystemUiVisibility = (StatusBarVisibility)((existing & ~bars) | (_theme.Light ? bars : 0));
        }
#pragma warning restore CS0618
    }

    private static Color Mix(Color from, Color to, float amount) => Color.Rgb(
        (int)(from.R + (to.R - from.R) * amount), (int)(from.G + (to.G - from.G) * amount),
        (int)(from.B + (to.B - from.B) * amount));
}
