using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// The "Shutting down" dialog shown while closing saves the chats and powers the Linux computer off
/// (which can take a little while). It covers the whole window so nothing can be clicked or typed
/// behind it, and uses the same indeterminate bar as "AI Busy".
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly TextBlock _shutdownStep = new() { FontSize = 13, Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private Control? _contentBeforeShutdown;

    /// <summary>Puts the dialog over whatever the window shows (the workspace or the setup wizard).</summary>
    private void ShowShutdownDialog()
    {
        if (_contentBeforeShutdown != null)
        {
            Trace.WriteLine("PersonaBotView.ShowShutdownDialog: already showing, nothing to do");
            return;
        }
        Trace.WriteLine($"PersonaBotView.ShowShutdownDialog enter: covering {Content?.GetType().Name ?? "nothing"}");
        var underneath = Content as Control;
        _contentBeforeShutdown = underneath ?? new Panel();
        Content = null;
        _contentBeforeShutdown.IsEnabled = false; // no typing into the composer behind the dialog
        var card = new StackPanel { Spacing = 12, Width = 320, HorizontalAlignment = HorizontalAlignment.Center };
        card.Children.Add(BrandMarks.HeaderMark(compact: false));
        card.Children.Add(new TextBlock { Text = Loc.Text("Shutting down…"), FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center });
        card.Children.Add(new TextBlock { Text = Loc.Text("Please wait. Your chats are being saved and this computer is powering off."), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Foreground = Brush("#D7E0F0") });
        // The same indeterminate bar and colour as "AI Busy" above the composer.
        card.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 8, Foreground = Brush("#4F8CFF"), Margin = new Thickness(20, 6) });
        card.Children.Add(_shutdownStep);
        var dialog = new Border
        {
            Background = Brush("#121A2B"), BorderBrush = Brush("#415271"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
            Padding = new Thickness(28, 24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = card
        };
        var overlay = new Border { Background = Brush("#CC080D18"), Child = dialog };
        var host = new Grid();
        host.Children.Add(_contentBeforeShutdown);
        host.Children.Add(overlay);
        Content = host;
        Trace.WriteLine("PersonaBotView.ShowShutdownDialog exit");
    }

    private void ShowShutdownStep(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Trace.WriteLine("PersonaBotView.ShowShutdownStep: " + text);
        _shutdownStep.Text = text;
    }

    /// <summary>Takes the dialog away again when closing was abandoned (the save failed).</summary>
    private void HideShutdownDialog()
    {
        if (_contentBeforeShutdown == null)
        {
            Trace.WriteLine("PersonaBotView.HideShutdownDialog: not showing, nothing to do");
            return;
        }
        Trace.WriteLine("PersonaBotView.HideShutdownDialog enter");
        var original = _contentBeforeShutdown;
        _contentBeforeShutdown = null;
        if (Content is Grid host) host.Children.Remove(original);
        original.IsEnabled = true;
        Content = original;
        Trace.WriteLine($"PersonaBotView.HideShutdownDialog exit: restored {original.GetType().Name}");
    }
}
