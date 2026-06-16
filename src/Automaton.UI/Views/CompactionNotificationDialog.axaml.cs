using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Automaton.UI.ViewModels;

namespace Automaton.UI.Views;

public partial class CompactionNotificationDialog : UserControl
{
    public CompactionNotificationDialog()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        KeyDown += OnDialogKeyDown;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        // ViewModel handles the countdown automatically
        var viewModel = this.DataContext as CompactionNotificationDialogViewModel;
        if (viewModel != null && viewModel.CountdownSeconds == 0)
        {
            // Reset countdown to 2 if it was somehow 0
            viewModel.CountdownSeconds = 2;
        }

        // Make sure the dialog can receive key events even though it's an overlay
        Focusable = true;
        Focus();
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is CompactionNotificationDialogViewModel vm)
        {
            vm.DismissCommand.Execute(null);
            e.Handled = true;
        }
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        base.OnUnloaded(e);
        // ViewModel will handle disposal of its countdown
    }
}
