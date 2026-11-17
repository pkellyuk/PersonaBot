using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// The microphone picker: a small pill right of the Control switch, in the same style, so the microphone the bots
/// listen with is always in view and one click to change. Pressed, it opens a list in the app's own look (a tick on
/// the one in use, the system's default marked), read afresh from the voice helper each time, so a microphone
/// plugged in since shows up. The choice is kept in the voice settings and used from the next time it listens.
/// </summary>
public sealed partial class PersonaBotView
{
    private const string DefaultMicrophone = "System default";

    private TextBlock? _micName;
    private StackPanel? _micList;
    private Popup? _micPopup;
    private bool _loadingMicrophones;

    /// <summary>The "Microphone" pill, or nothing when this computer has no voice.</summary>
    private Control? BuildMicPicker()
    {
        if (Voice is not { } voice)
        {
            Trace.WriteLine("PersonaBotView.BuildMicPicker: no voice on this computer; no picker");
            return null;
        }
        var chosen = VoicePreferences.Microphone;
        Trace.WriteLine($"PersonaBotView.BuildMicPicker enter: {chosen ?? DefaultMicrophone}");
        // The helper starts with the default; it's told the choice (now, and again whenever it restarts).
        voice.UseMicrophone(chosen);

        _micName = new TextBlock
        {
            Text = chosen ?? DefaultMicrophone, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Brush("#E8EEF8"),
            MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        var face = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        face.Children.Add(UiIcons.Icon(UiIcons.Microphone, Brush(SwitchAccent), 14));
        face.Children.Add(_micName);
        face.Children.Add(UiIcons.Icon(UiIcons.ChevronDown, Brush("#8E9AB3"), 12));
        var button = new Button
        {
            Content = face, Padding = new Thickness(12, 3, 10, 3), CornerRadius = new CornerRadius(20), MinHeight = 24,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = new Cursor(StandardCursorType.Hand),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Resources["ButtonBackgroundPointerOver"] = Brush(SwitchHover);
        button.Resources["ButtonBackgroundPressed"] = Brush(SwitchHover);
        ToolTip.SetTip(button, Loc.Text("The microphone the bots listen with (the microphone buttons, and Live voice). Changes take effect the next time it listens."));

        _micList = new StackPanel { Spacing = 2, MinWidth = 260, MaxWidth = 360 };
        var popupBody = new Border
        {
            Background = Brush("#101A2B"), BorderBrush = Brush(SwitchEdge), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(6), Child = _micList,
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 8, Blur = 24, Color = Color.FromArgb(140, 0, 0, 0) })
        };
        _micPopup = new Popup
        {
            Child = popupBody, PlacementTarget = button, Placement = PlacementMode.BottomEdgeAlignedLeft, VerticalOffset = 6,
            IsLightDismissEnabled = true
        };
        button.Click += (_, _) =>
        {
            if (_micPopup.IsOpen)
            {
                _micPopup.IsOpen = false;
                return;
            }
            Trace.WriteLine("PersonaBotView.BuildMicPicker: opened");
            ShowMicrophones(null, loading: true);
            _micPopup.IsOpen = true;
            _ = LoadMicrophonesAsync(voice);
        };

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = Loc.Text("Microphone"), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 1), Foreground = Brush("#C9D5E8") });
        stack.Children.Add(button);
        // The popup lives in the pill's tree, so it has a parent to open from.
        stack.Children.Add(_micPopup);
        Trace.WriteLine("PersonaBotView.BuildMicPicker exit");
        return new Border
        {
            Child = stack, Background = Brush(SwitchBar), BorderBrush = Brush(SwitchEdge), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18), Padding = new Thickness(3), VerticalAlignment = VerticalAlignment.Center
        };
    }

    /// <summary>Fills the list: "System default" first, then each microphone, a tick on the one in use.</summary>
    private void ShowMicrophones(IReadOnlyList<(string Name, string Label)>? names, bool loading, string? problem = null)
    {
        if (_micList is not { } list) return;
        list.Children.Clear();
        list.Children.Add(new TextBlock { Text = Loc.Text("LISTEN WITH"), FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = Brush("#7D8BA6"), Margin = new Thickness(10, 4, 10, 4), LetterSpacing = 0.8 });
        var chosen = VoicePreferences.Microphone;
        // The system's default, by name when known (the helper lists it first).
        var systemDefault = names is { Count: > 0 } ? names[0] : default((string Name, string Label)?);
        list.Children.Add(MicRow(DefaultMicrophone, systemDefault?.Label, chosen == null, null));
        foreach (var (name, label) in names ?? [])
        {
            list.Children.Add(MicRow(label, name == systemDefault?.Name ? "default" : null, chosen == name, name));
        }
        // A picked microphone that's unplugged stays listed, so the choice isn't lost (the default is used meanwhile).
        if (chosen != null && names != null && names.All(m => m.Name != chosen)) list.Children.Add(MicRow(chosen, "not connected", true, chosen));
        if (loading || problem != null)
        {
            list.Children.Add(new TextBlock
            {
                Text = problem ?? "Looking for microphones…", FontSize = 11, Foreground = Brush(problem == null ? "#7D8BA6" : "#FCA5A5"),
                Margin = new Thickness(10, 6, 10, 4), TextWrapping = TextWrapping.Wrap
            });
        }
    }

    /// <summary>One microphone in the list: a tick when in use, its name, and a small note (default, not connected).</summary>
    private Button MicRow(string title, string? note, bool selected, string? pick)
    {
        var tick = new Border { Width = 16, Child = selected ? UiIcons.Icon("M5,12.5 L10,17 L19,7", Brush(SwitchAccent), 14) : null };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = title, FontSize = 12.5, FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = Brush(selected ? "#F3F7FF" : "#C9D5E8"), TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (note != null) text.Children.Add(new TextBlock { Text = note, FontSize = 10.5, Foreground = Brush("#7D8BA6"), TextTrimming = TextTrimming.CharacterEllipsis });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(tick);
        row.Children.Add(UiIcons.Icon(UiIcons.Microphone, Brush(selected ? SwitchAccent : "#8E9AB3"), 14));
        row.Children.Add(text);
        var button = new Button
        {
            Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 6), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0),
            Background = selected ? new SolidColorBrush(Color.FromArgb(40, 0x76, 0xDC, 0xC6)) : Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        button.Resources["ButtonBackgroundPointerOver"] = Brush(SwitchHover);
        button.Resources["ButtonBackgroundPressed"] = Brush(SwitchHover);
        button.Click += (_, _) => PickMicrophone(pick);
        return button;
    }

    /// <summary>The person picked <paramref name="name"/> (null: the system's default).</summary>
    private void PickMicrophone(string? name)
    {
        if (_micPopup != null) _micPopup.IsOpen = false;
        if (name == VoicePreferences.Microphone) return;
        Trace.WriteLine($"PersonaBotView.PickMicrophone: {name ?? DefaultMicrophone}");
        VoicePreferences.Microphone = name;
        if (!_preview)
        {
            try { _settings.Save(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.TraceWarning($"PersonaBotView.PickMicrophone: couldn't save: {ex.Message}"); }
        }
        Voice?.UseMicrophone(name);
        if (_micName != null) _micName.Text = name ?? DefaultMicrophone;
        // Live voice picks it up straight away: its listening restarts on the new microphone.
        PauseLiveListening();
        SetStatus(Loc.Format("Listening with {0}.", name ?? "the system's default microphone"));
    }

    /// <summary>Reads the microphones connected now (Live's listening lets go briefly, so the list can be re-read).</summary>
    private async Task LoadMicrophonesAsync(IVoice voice)
    {
        if (_loadingMicrophones) return;
        _loadingMicrophones = true;
        Trace.WriteLine("PersonaBotView.LoadMicrophonesAsync enter");
        try
        {
            // An open microphone keeps the helper from re-reading its devices: Live lets go, and listens again after.
            PauseLiveListening();
            IReadOnlyList<(string Name, string Label)> names;
            try
            {
                names = await voice.MicrophonesAsync(_lifetime.Token);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
            {
                Trace.TraceWarning($"PersonaBotView.LoadMicrophonesAsync: couldn't list them: {ex.Message}");
                await Dispatcher.UIThread.InvokeAsync(() => ShowMicrophones(null, loading: false, "Couldn't list the microphones: " + ex.Message));
                return;
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ShowMicrophones(names, loading: false, names.Count == 0 ? "No microphones found." : null);
                // The pill shows the full name of the one in use.
                if (_micName != null && VoicePreferences.Microphone is { } chosen && names.FirstOrDefault(m => m.Name == chosen) is { Label: { Length: > 0 } label }) _micName.Text = label;
            });
            Trace.WriteLine($"PersonaBotView.LoadMicrophonesAsync exit: {names.Count} microphone(s), chosen {VoicePreferences.Microphone ?? DefaultMicrophone}");
        }
        finally
        {
            _loadingMicrophones = false;
        }
    }
}
