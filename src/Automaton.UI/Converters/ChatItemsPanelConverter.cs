using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data.Converters;

namespace Automaton.UI.Converters;

/// <summary>
/// Measure chats exactly; virtualize only histories too long to measure at once.
///
/// The virtualized list measures only the bubbles on screen and guesses the height of the rest
/// from them. Chat bubbles range from one line to tens of thousands of pixels, so in a long chat
/// that guess swung between about 60,000 and 950,000 pixels as different bubbles came into
/// view: the scrollbar jittered whenever it was dragged, and the content jumped with it
/// (8 Nov 2026). Avalonia 12 gives no way to supply the estimates, so the only steady scrollbar
/// is the exact one. Measuring every bubble costs about 1.2 s at 470 bubbles and 7.7 s at 1,500,
/// paid when the chat opens or "load older" is pressed, not while scrolling. A chat opens with
/// its latest page, so it only grows past the limit after many presses of "load older".
/// </summary>
public sealed class ChatItemsPanelConverter : IValueConverter
{
    public static ChatItemsPanelConverter Instance { get; } = new();
    public const int ExactLayoutMessageLimit = 800;
    private static readonly ITemplate<Panel?> ExactPanel = new FuncTemplate<Panel?>(() => new StackPanel());
    private static readonly ITemplate<Panel?> VirtualPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is int count && count > ExactLayoutMessageLimit ? VirtualPanel : ExactPanel;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
