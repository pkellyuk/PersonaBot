using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// "Recommended": the providers PersonaBot suggests (<see cref="RecommendedProviders"/>), above the provider fields in
/// the setup wizard and in Settings. One click fills in the provider type, address and model; a link gets a key.
/// </summary>
public sealed partial class PersonaBotView
{
    /// <summary>
    /// The recommendations, filling <paramref name="provider"/>, <paramref name="url"/> and <paramref name="model"/>
    /// when chosen and then putting the cursor in <paramref name="key"/>. A recommendation those fields already hold
    /// says "In use" instead of offering itself.
    /// </summary>
    private Control RecommendedProvidersPanel(ComboBox provider, TextBox url, TextBox model, TextBox key)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(key);
        Trace.WriteLine($"PersonaBotView.RecommendedProvidersPanel: {RecommendedProviders.All.Count} recommendation(s)");
        var panel = new StackPanel { Spacing = 8 };
        var cards = new StackPanel { Spacing = 8 };
        panel.Children.Add(Label(Loc.Text("Recommended")));
        panel.Children.Add(cards);
        void Draw()
        {
            cards.Children.Clear();
            var inUse = RecommendedProviders.Matching(url.Text, model.Text);
            foreach (var recommended in RecommendedProviders.All) cards.Children.Add(Card(recommended, ReferenceEquals(recommended, inUse)));
        }
        Control Card(RecommendedProvider recommended, bool inUse)
        {
            var words = new StackPanel { Spacing = 2 };
            var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            title.Children.Add(new TextBlock { Text = recommended.ModelName, FontWeight = FontWeight.SemiBold, FontSize = 15 });
            title.Children.Add(new TextBlock { Text = recommended.Model, FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"), FontSize = 12, Foreground = Brush(UiKit.Muted), VerticalAlignment = VerticalAlignment.Center });
            if (inUse)
                title.Children.Add(new Border
                {
                    Background = Brush("#173B2E"), BorderBrush = Brush("#22C98F"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(999), Padding = new Thickness(8, 1),
                    Child = new TextBlock { Text = Loc.Text("✓ In use"), FontSize = 11, Foreground = Brush("#7EF0C2") }, VerticalAlignment = VerticalAlignment.Center
                });
            words.Children.Add(title);
            words.Children.Add(new TextBlock { Text = Loc.Text(recommended.Why), TextWrapping = TextWrapping.Wrap, Foreground = Brush("#A9B5CC"), FontSize = 13 });
            var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            if (!inUse)
            {
                var use = Button(Loc.Format("Use {0}", recommended.ModelName), () => Use(recommended), ButtonKind.Primary);
                use.Margin = new Thickness(0, 0, 8, 0);
                buttons.Children.Add(use);
            }
            buttons.Children.Add(Button(Loc.Text("Get an API key"), () => _ = OpenLinkAsync(recommended.KeysUrl), ButtonKind.Secondary, UiIcons.OpenOut));
            ToolTip.SetTip(buttons.Children[^1], Loc.Format("Opens {0} in your browser", recommended.KeysUrl));
            var body = new StackPanel { Spacing = 0 };
            body.Children.Add(words);
            body.Children.Add(buttons);
            return new Border
            {
                Background = Brush("#16213A"), BorderBrush = Brush(inUse ? "#22C98F" : "#2A3853"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 12), Child = body
            };
        }
        void Use(RecommendedProvider recommended)
        {
            Trace.WriteLine($"PersonaBotView.RecommendedProvidersPanel: {recommended.ModelName} chosen ({recommended.BaseUrl}, {recommended.Model})");
            provider.SelectedIndex = recommended.ProviderType == "openai-responses" ? 1 : 0;
            url.Text = recommended.BaseUrl;
            model.Text = recommended.Model;
            // The key is the one thing left: put the cursor there.
            if (string.IsNullOrEmpty(key.Text)) key.PlaceholderText = Loc.Format("Paste your {0} API key", recommended.Name);
            key.Focus();
        }
        // The wizard's fields outlive its pages: follow them only while this panel is on screen.
        void Changed(object? sender, TextChangedEventArgs e) => Draw();
        panel.AttachedToVisualTree += (_, _) => { url.TextChanged += Changed; model.TextChanged += Changed; Draw(); };
        panel.DetachedFromVisualTree += (_, _) => { url.TextChanged -= Changed; model.TextChanged -= Changed; };
        Draw();
        return panel;
    }

    /// <summary>Opens a web page in the person's browser.</summary>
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
