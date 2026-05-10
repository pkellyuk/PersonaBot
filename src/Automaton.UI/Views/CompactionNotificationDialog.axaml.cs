using Avalonia.Controls;
using Avalonia.Interactivity;
using Automaton.UI.ViewModels;

namespace Automaton.UI.Views;

public partial class CompactionNotificationDialog : UserControl
{
    public CompactionNotificationDialog()
    {
        InitializeComponent();
        Loaded += OnLoaded;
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
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        base.OnUnloaded(e);
        // ViewModel will handle disposal of its countdown
    }
}
