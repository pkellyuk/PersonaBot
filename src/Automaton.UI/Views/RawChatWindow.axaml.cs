using Avalonia;
using Avalonia.Controls;
using System;

namespace Automaton.UI.Views;

public partial class RawChatWindow : Window
{
    private static RawChatWindow? _instance;
    private readonly System.Text.StringBuilder _content = new();

    public static RawChatWindow? Instance => _instance;

    public RawChatWindow()
    {
        InitializeComponent();
        _instance = this;
    }

    public static void ClearInstance()
    {
        _instance = null;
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