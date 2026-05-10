using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Automaton.UI.Views;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog()
    {
        InitializeComponent();
    }
    
    public ConfirmDialog(string title, string message, string confirmText = "Delete")
    {
        DataContext = new ConfirmDialogViewModel
        {
            Title = title,
            Message = message,
            ConfirmText = confirmText
        };
        InitializeComponent();
    }
    
    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        Close(true);
    }
    
    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }
}

public class ConfirmDialogViewModel
{
    public string Title { get; set; } = "Confirm";
    public string Message { get; set; } = "Are you sure?";
    public string ConfirmText { get; set; } = "Confirm";
}
