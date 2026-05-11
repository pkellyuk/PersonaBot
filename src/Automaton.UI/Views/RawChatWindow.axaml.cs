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
        // Check filter toggles
        bool showLocal = ShowLocalCheckBox?.IsChecked ?? true;
        bool showRemote = ShowRemoteCheckBox?.IsChecked ?? true;

        // Determine type from prefix
        bool isLocal = text.StartsWith("[LOCAL]", StringComparison.Ordinal);
        bool isRemote = text.StartsWith("[REMOTE]", StringComparison.Ordinal);

        if ((isLocal && !showLocal) || (isRemote && !showRemote))
        {
            return;
        }

        _content.AppendLine(text);
        ContentTextBox.Text = _content.ToString();

        // Auto-scroll to bottom
        ContentTextBox.CaretIndex = ContentTextBox.Text.Length;
    }

    public void AppendLocalContent(string text)
    {
        AppendContent("[LOCAL] " + text);
    }

    public void AppendRemoteContent(string text)
    {
        AppendContent("[REMOTE] " + text);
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