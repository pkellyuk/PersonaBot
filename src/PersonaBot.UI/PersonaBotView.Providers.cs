using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private readonly Dictionary<string, Bitmap> _providerIcons = [];

    private Control RecommendedProvidersPanel(ComboBox provider, TextBox url, TextBox model, TextBox key, TextBox thinkingLevels)
    {
        string Protocol() => provider.SelectedIndex == 1 ? "openai-responses" : "openai-compatible";
        var currentPreset = RecommendedProviders.Matching(url.Text, model.Text, Protocol());
        var automaticThinkingLevels = string.Join(", ", currentPreset?.ThinkingLevels ?? []);
        var presets = UiKit.FieldLook(new ComboBox
        {
            ItemsSource = RecommendedProviders.All,
            PlaceholderText = Loc.Text("Choose a provider preset"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = new FuncDataTemplate<RecommendedProvider>((preset, _) =>
            {
                if (preset == null) return null;
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(new Image { Source = ProviderIcon(preset.Icon), Width = 18, Height = 18 });
                row.Children.Add(new TextBlock { Text = preset.Name, VerticalAlignment = VerticalAlignment.Center });
                if (preset == RecommendedProviders.DeepSeekFlash)
                    row.Children.Add(new TextBlock { Text = Loc.Text("Recommended"), Foreground = Brush(UiKit.Muted),
                        FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
                return row;
            })
        });
        var description = UiKit.Hint("");
        var keyLink = Button(Loc.Text("Get an API key"), () =>
        {
            if (presets.SelectedItem is RecommendedProvider preset) _ = OpenLinkAsync(preset.KeysUrl);
        }, ButtonKind.Secondary, UiIcons.OpenOut);
        keyLink.HorizontalAlignment = HorizontalAlignment.Left;
        var panel = new StackPanel { Spacing = 6, Children = { presets, description, keyLink } };
        var updating = false;
        var previousUrl = url.Text;

        void Refresh()
        {
            var preset = presets.SelectedItem as RecommendedProvider;
            thinkingLevels.IsEnabled = preset?.ThinkingLevels.Count != 0;
            thinkingLevels.PlaceholderText = thinkingLevels.IsEnabled
                ? Loc.Text("e.g. none,high,max")
                : Loc.TextFor("thinking effort", "provider default");
            description.IsVisible = preset != null;
            keyLink.IsVisible = preset != null;
            if (preset == null) return;
            description.Text = string.IsNullOrEmpty(preset.Why)
                ? preset.ModelName
                : preset.ModelName + " · " + Loc.Text(preset.Why);
            ToolTip.SetTip(keyLink, Loc.Format("Opens {0} in your browser", preset.KeysUrl));
        }

        void ApplyPreset(object? sender, SelectionChangedEventArgs e)
        {
            if (updating || presets.SelectedItem is not RecommendedProvider preset) return;
            updating = true;
            try
            {
                if (!Settings.SameProviderOrigin(url.Text, preset.BaseUrl)) key.Text = "";
                provider.SelectedIndex = preset.ProviderType == "openai-responses" ? 1 : 0;
                url.Text = preset.BaseUrl;
                previousUrl = preset.BaseUrl;
                model.Text = preset.Model;
                currentPreset = preset;
                automaticThinkingLevels = string.Join(", ", preset.ThinkingLevels);
                thinkingLevels.Text = automaticThinkingLevels;
                key.PlaceholderText = Loc.Format("Paste your {0} API key", preset.Name);
                Refresh();
            }
            finally { updating = false; }
        }

        void SyncSelection()
        {
            if (updating) return;
            updating = true;
            try
            {
                if (Uri.TryCreate(url.Text, UriKind.Absolute, out _) && url.Text != previousUrl)
                {
                    if (!Settings.SameProviderOrigin(previousUrl, url.Text)) key.Text = "";
                    previousUrl = url.Text;
                }
                var preset = RecommendedProviders.Matching(url.Text, model.Text, Protocol());
                if (preset != currentPreset)
                {
                    var useAutomaticLevels = string.IsNullOrWhiteSpace(thinkingLevels.Text) ||
                        thinkingLevels.Text == automaticThinkingLevels;
                    currentPreset = preset;
                    automaticThinkingLevels = string.Join(", ", preset?.ThinkingLevels ?? []);
                    if (useAutomaticLevels || preset?.ThinkingLevels.Count == 0)
                        thinkingLevels.Text = automaticThinkingLevels;
                }
                presets.SelectedItem = preset;
                Refresh();
            }
            finally { updating = false; }
        }

        void TextChanged(object? sender, TextChangedEventArgs e) => SyncSelection();
        void ProtocolChanged(object? sender, SelectionChangedEventArgs e) => SyncSelection();
        presets.SelectionChanged += ApplyPreset;
        panel.AttachedToVisualTree += (_, _) =>
        {
            url.TextChanged += TextChanged;
            model.TextChanged += TextChanged;
            provider.SelectionChanged += ProtocolChanged;
            SyncSelection();
        };
        panel.DetachedFromVisualTree += (_, _) =>
        {
            url.TextChanged -= TextChanged;
            model.TextChanged -= TextChanged;
            provider.SelectionChanged -= ProtocolChanged;
        };
        SyncSelection();
        return panel;
    }

    private Bitmap ProviderIcon(string id)
    {
        if (_providerIcons.TryGetValue(id, out var icon)) return icon;
        using var asset = AssetLoader.Open(new Uri($"avares://PersonaBot.UI/Assets/providers/{id}.png"));
        return _providerIcons[id] = new Bitmap(asset);
    }

    private async Task OpenLinkAsync(string link)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(link);
        Trace.WriteLine($"PersonaBotView.OpenLinkAsync enter: {link}");
        if (TopLevel.GetTopLevel(this)?.Launcher is not { } launcher)
        {
            Trace.TraceWarning("PersonaBotView.OpenLinkAsync exit: no launcher to open links with");
            return;
        }
        var opened = await launcher.LaunchUriAsync(new Uri(link));
        Trace.WriteLine($"PersonaBotView.OpenLinkAsync exit: opened={opened}");
    }
}
