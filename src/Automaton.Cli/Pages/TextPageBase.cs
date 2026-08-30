using System.Text;
using Automaton.Cli.Shell;
using Terminal.Gui;
using TuiApplication = Terminal.Gui.Application;

namespace Automaton.Cli.Pages;

/// <summary>
/// Base class for read-only text pages (Inbox, Goals, Devices, Settings).
/// Each page owns a root view hosting a read-only <see cref="TextView"/> whose
/// content is produced by <see cref="BuildContentAsync"/> on a background task
/// and swapped in on the UI thread. Content is rebuilt on navigation.
/// </summary>
internal abstract class TextPageBase : IShellPage
{
    private readonly TextView _textView;
    private string _lastContent = string.Empty;
    private int _refreshGeneration;

    protected TextPageBase(string id, string title)
    {
        Id = id;
        Title = title;

        _textView = new TextView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ReadOnly = true,
            WordWrap = true,
            ColorScheme = Colors.Base,
            CanFocus = true
        };

        Root = new View
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            CanFocus = false
        };
        Root.Add(_textView);
    }

    public string Id { get; }

    public string Title { get; }

    public View Root { get; }

    public void OnNavigatedTo() => Refresh();

    public void OnNavigatedFrom()
    {
    }

    public void FocusContent() => _textView.SetFocus();

    public bool HandleDialogKeys(View.KeyEventEventArgs args) => false;

    public void HandleGlobalKeyFallback(View.KeyEventEventArgs args)
    {
    }

    public void HandleShellCommand(ShellCommand command)
    {
    }

    public void SignalInputLoopEnd()
    {
    }

    /// <summary>Rebuilds the page content in the background and swaps it in on the UI thread.</summary>
    public void Refresh()
    {
        var generation = ++_refreshGeneration;
        _ = Task.Run(async () =>
        {
            string content;
            try
            {
                content = await BuildContentAsync();
            }
            catch (Exception ex)
            {
                content = $"{Title}\n{new string('=', Title.Length)}\n\nFailed to load: {ex.Message}";
            }

            if (generation != _refreshGeneration)
            {
                return;
            }

            TuiApplication.MainLoop?.Invoke(() =>
            {
                if (generation != _refreshGeneration)
                {
                    return;
                }

                if (!string.Equals(_lastContent, content, StringComparison.Ordinal))
                {
                    _lastContent = content;
                    _textView.Text = content;
                }
            });
        });
    }

    /// <summary>Produces the page body text.</summary>
    protected abstract Task<string> BuildContentAsync();

    protected static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (text.Length <= maxLength)
        {
            return text;
        }

        return text[..(maxLength - 3)] + "...";
    }
}
