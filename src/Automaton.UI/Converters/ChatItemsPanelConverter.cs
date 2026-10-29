using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data.Converters;

namespace Automaton.UI.Converters;

/// <summary>Measure ordinary paged chats exactly; virtualize only large loaded histories.</summary>
public sealed class ChatItemsPanelConverter : IValueConverter
{
    public static ChatItemsPanelConverter Instance { get; } = new();
    private const int ExactLayoutMessageLimit = 200;
    private static readonly ITemplate<Panel?> ExactPanel = new FuncTemplate<Panel?>(() => new StackPanel());
    private static readonly ITemplate<Panel?> VirtualPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is int count && count > ExactLayoutMessageLimit ? VirtualPanel : ExactPanel;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
