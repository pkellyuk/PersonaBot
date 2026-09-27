using Avalonia.Controls;
using Avalonia.Interactivity;
using Automaton.UI.ViewModels;

namespace Automaton.UI.Views;

/// <summary>
/// The window a transfer runs in front of. Deliberately non-modal: a send can take a
/// while and there is no reason to hold the app still for it.
/// </summary>
public partial class FileTransferProgressWindow : Window
{
    public FileTransferProgressWindow()
    {
        InitializeComponent();
    }

    public static FileTransferProgressWindow Show(Window? owner, FileTransferProgressViewModel viewModel)
    {
        var window = new FileTransferProgressWindow { DataContext = viewModel };

        if (owner != null)
        {
            window.Show(owner);
        }
        else
        {
            window.Show();
        }

        return window;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
