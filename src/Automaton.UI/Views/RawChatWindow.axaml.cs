using Avalonia;
using Avalonia.Controls;
using System;

namespace Automaton.UI.Views;

public partial class RawChatWindow : Window
{
    private readonly System.Text.StringBuilder _content = new();

    public RawChatWindow()
    {
        InitializeComponent();
    }

    public void AppendContent(string text)
    {
        _content.AppendLine(text);
        ContentTextBox.Text = _content.ToString();

        // Auto-scroll to bottom
        ContentTextBox.CaretIndex = ContentTextBox.Text.Length;
    }

    public void SetStatus(string status)
    {
        StatusText.Text = status;
    }

    public void Clear()
    {
        _content.Clear();
        ContentTextBox.Text = string.Empty;
        StatusText.Text = string.Empty;
    }

    private void OnClearClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Clear();
    }
}