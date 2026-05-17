using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Automaton.Core.Services;

namespace Automaton.UI.Controls;

/// <summary>
/// Cross-platform selectable-text surface. On desktop it hosts a SelectableTextBlock
/// (keyboard-friendly, drag-selectable). On Android it hosts a read-only TextBox so
/// the platform's native text-selection UI (drag handles, "Copy / Select all" toolbar,
/// magnifier) takes over, which SelectableTextBlock does not provide on mobile.
/// </summary>
public class SelectableText : ContentControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<SelectableText, string?>(nameof(Text));

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public static readonly StyledProperty<TextWrapping> TextWrappingProperty =
        AvaloniaProperty.Register<SelectableText, TextWrapping>(nameof(TextWrapping), TextWrapping.NoWrap);

    public TextWrapping TextWrapping
    {
        get => GetValue(TextWrappingProperty);
        set => SetValue(TextWrappingProperty, value);
    }

    public SelectableText()
    {
        AutomatonDebug.Log("SelectableText.ctor: Entry");

        var useAndroidVariant = OperatingSystem.IsAndroid();
        Content = useAndroidVariant ? BuildAndroidVariant() : BuildDesktopVariant();

        AutomatonDebug.Log($"SelectableText.ctor: Exiting - useAndroidVariant={useAndroidVariant}");
    }

    private Control BuildDesktopVariant()
    {
        var stb = new SelectableTextBlock();
        stb.Bind(TextBlock.TextProperty, this.GetObservable(TextProperty));
        stb.Bind(TextBlock.TextWrappingProperty, this.GetObservable(TextWrappingProperty));
        stb.Bind(TextBlock.ForegroundProperty, this.GetObservable(ForegroundProperty));
        stb.Bind(TextBlock.FontSizeProperty, this.GetObservable(FontSizeProperty));
        stb.Bind(TextBlock.FontStyleProperty, this.GetObservable(FontStyleProperty));
        stb.Bind(TextBlock.FontFamilyProperty, this.GetObservable(FontFamilyProperty));
        stb.Bind(TextBlock.FontWeightProperty, this.GetObservable(FontWeightProperty));
        return stb;
    }

    private Control BuildAndroidVariant()
    {
        var tb = new TextBox
        {
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            IsTabStop = false,
            CaretBrush = Brushes.Transparent,
            AcceptsReturn = false,
            TextWrapping = TextWrapping,
        };
        tb.Bind(TextBox.TextProperty, this.GetObservable(TextProperty));
        tb.Bind(TextBox.TextWrappingProperty, this.GetObservable(TextWrappingProperty));
        tb.Bind(TextBox.ForegroundProperty, this.GetObservable(ForegroundProperty));
        tb.Bind(TextBox.FontSizeProperty, this.GetObservable(FontSizeProperty));
        tb.Bind(TextBox.FontStyleProperty, this.GetObservable(FontStyleProperty));
        tb.Bind(TextBox.FontFamilyProperty, this.GetObservable(FontFamilyProperty));
        tb.Bind(TextBox.FontWeightProperty, this.GetObservable(FontWeightProperty));
        return tb;
    }
}
