using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Automaton.UI.ViewModels;

namespace Automaton.UI.Views;

public partial class RenameThreadDialog : Window
{
    public RenameThreadDialogViewModel? ViewModel => DataContext as RenameThreadDialogViewModel;
    
    public RenameThreadDialog()
    {
        InitializeComponent();
    }
    
    public RenameThreadDialog(RenameThreadDialogViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        
        // Focus the text box and select all text
        Loaded += OnLoaded;
    }
    
    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        // Focus the text box and select all text
        ThreadNameTextBox.Focus();
        ThreadNameTextBox.SelectionStart = 0;
        ThreadNameTextBox.SelectionEnd = ThreadNameTextBox.Text?.Length ?? 0;
    }
    
    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.Confirm();
        }
        Close(true);
    }
    
    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.Cancel();
        }
        Close(false);
    }
}
