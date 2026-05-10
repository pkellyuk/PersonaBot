using Avalonia.Controls;
using Avalonia.Interactivity;
using Automaton.UI.Models;
using Automaton.UI.ViewModels;

namespace Automaton.UI.Views;

public partial class ToolCallsPopupWindow : Window
{
    public ToolCallsPopupWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is IDisposable disposable)
        {
            disposable.Dispose();
        }

        base.OnClosed(e);
    }

    public static ToolCallsPopupWindow Create(ChatMessage message)
    {
        return new ToolCallsPopupWindow
        {
            DataContext = new ToolCallsPopupViewModel(message)
        };
    }

    private void OnItemClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not ToolActivityEntry entry)
            return;

        // Find the matching call/result pair and open a detail window
        var vm = DataContext as ToolCallsPopupViewModel;
        if (vm == null)
            return;

        var (callEntry, resultEntry) = vm.FindPair(entry);

        var detailWindow = new ToolCallDetailWindow
        {
            DataContext = new ToolCallDetailViewModel(callEntry, resultEntry)
        };

        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner != null)
        {
            detailWindow.Show(owner);
            return;
        }

        detailWindow.Show();
    }
}
