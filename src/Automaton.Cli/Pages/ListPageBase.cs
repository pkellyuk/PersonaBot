using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Cli.Shell;
using Terminal.Gui;
using TuiApplication = Terminal.Gui.Application;

namespace Automaton.Cli.Pages;

/// <summary>
/// A single selectable row in a list page. <see cref="ToString"/> returns the
/// display text (gui.cs <c>ListView</c> renders it via the default aspect
/// getter); <see cref="Tag"/> carries the underlying model object so action
/// keys can operate on the selected row.
/// </summary>
internal sealed record PageListItem(string Text, object? Tag = null)
{
    public override string ToString() => Text;
}

/// <summary>
/// Base class for selectable list pages (Phase 3: Inbox, Goals, Devices).
/// A <see cref="ListView"/> whose rows come from <see cref="BuildItemsAsync"/>,
/// a one-line footer describing the page's keys plus a status message, and an
/// inline single-line prompt for text entry (used by the Goals page's "new
/// goal"). Esc closes back to chat, 'r' refreshes, and pages map their own
/// action keys via <see cref="HandleActionKey"/>. Replaces the read-only
/// text-page base for these pages so the CLI has no read-only page left
/// (spec §3.5).
/// </summary>
internal abstract class ListPageBase : IShellPage
{
    private readonly ListView _listView;
    private readonly Label _footer;
    private readonly Label _promptLabel;
    private readonly TextField _promptField;
    private readonly List<PageListItem> _items = [];
    private int _refreshGeneration;
    private TaskCompletionSource<string?>? _promptTcs;

    protected ListPageBase(string id, string title)
    {
        Id = id;
        Title = title;

        _listView = new ListView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(2),
            ColorScheme = Colors.Base,
            CanFocus = true
        };
        _listView.SelectedItemChanged += _ => UpdateFooter();

        _footer = new Label(string.Empty)
        {
            X = 0,
            Y = Pos.AnchorEnd(2),
            Width = Dim.Fill(),
            Height = 1,
            ColorScheme = Colors.Base
        };

        _promptLabel = new Label(string.Empty)
        {
            X = 0,
            Y = Pos.AnchorEnd(1),
            Width = 26,
            Height = 1,
            ColorScheme = Colors.Base
        };
        _promptField = new TextField(string.Empty)
        {
            X = 26,
            Y = Pos.AnchorEnd(1),
            Width = Dim.Fill(1)
        };
        _promptField.KeyPress += OnPromptKeyPress;

        Root = new View
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            CanFocus = false
        };

        // The prompt views are added/removed on demand (PromptForTextAsync /
        // CompletePrompt). They must not be added here: this constructor runs
        // before TuiApplication.Init(), and toggling View.Visible pre-init
        // crashes gui.cs (View.Clear → View.Move against a null driver).
        Root.Add(_listView, _footer);
    }

    public string Id { get; }

    public string Title { get; }

    public View Root { get; }

    /// <summary>Raised when the user presses Esc so the shell can navigate back to chat.</summary>
    public event Action? CloseRequested;

    public void OnNavigatedTo() => Refresh();

    public void OnNavigatedFrom() => CompletePrompt(null);

    public void FocusContent() => _listView.SetFocus();

    public bool HandleDialogKeys(View.KeyEventEventArgs args) => false;

    public void HandleShellCommand(ShellCommand command)
    {
    }

    public void SignalInputLoopEnd()
    {
    }

    public void HandleGlobalKeyFallback(View.KeyEventEventArgs args)
    {
        var key = args.KeyEvent.Key;

        if (key == (Key)'r' || key == Key.R)
        {
            args.Handled = true;
            Refresh();
            return;
        }

        if (key == Key.Esc)
        {
            args.Handled = true;
            CompletePrompt(null);
            CloseRequested?.Invoke();
            return;
        }

        HandleActionKey(args);
    }

    /// <summary>Rebuilds the row list in the background and swaps it in on the UI thread.</summary>
    public void Refresh()
    {
        var generation = ++_refreshGeneration;
        _ = Task.Run(async () =>
        {
            List<PageListItem> items;
            try
            {
                items = await BuildItemsAsync();
            }
            catch (Exception ex)
            {
                items = [new PageListItem($"Failed to load: {ex.Message}")];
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

                _items.Clear();
                _items.AddRange(items);
                _listView.SetSource(_items);

                if (_items.Count == 0)
                {
                    _items.Add(new PageListItem("(empty)"));
                    _listView.SetSource(_items);
                    _listView.SelectedItem = 0;
                }
                else if (_listView.SelectedItem >= _items.Count)
                {
                    _listView.SelectedItem = _items.Count - 1;
                }

                UpdateFooter();
            });
        });
    }

    /// <summary>
    /// Shows the inline prompt and returns the entered text (or null when the
    /// user cancels with Esc). Must be called on the UI thread; the returned
    /// task completes asynchronously from the prompt's Enter/Esc key press.
    /// </summary>
    public Task<string?> PromptForTextAsync(string label)
    {
        CompletePrompt(null);

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _promptTcs = tcs;
        _promptLabel.Text = label;
        _promptField.Text = string.Empty;

        if (_promptLabel.SuperView == null)
        {
            Root.Add(_promptLabel, _promptField);
        }

        _promptField.SetFocus();
        return tcs.Task;
    }

    /// <summary>Produces the page's rows.</summary>
    protected abstract Task<List<PageListItem>> BuildItemsAsync();

    /// <summary>Footer hint listing the page's keys and any selection context.</summary>
    protected virtual string BuildFooter() => "↑/↓ select   r refresh   Esc back";

    /// <summary>Routes a key the base did not claim to the page's actions.</summary>
    protected virtual void HandleActionKey(View.KeyEventEventArgs args)
    {
    }

    /// <summary>The currently selected row, or null when the list is empty.</summary>
    protected PageListItem? SelectedItem =>
        _listView.SelectedItem >= 0 && _listView.SelectedItem < _items.Count
            ? _items[_listView.SelectedItem]
            : null;

    /// <summary>Sets the footer text (used for status messages after an action).</summary>
    protected void SetFooter(string text)
    {
        var mainLoop = TuiApplication.MainLoop;
        if (mainLoop == null)
        {
            _footer.Text = text;
            return;
        }

        mainLoop.Invoke(() =>
        {
            _footer.Text = text;
            _footer.SetNeedsDisplay();
        });
    }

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

    private void OnPromptKeyPress(View.KeyEventEventArgs e)
    {
        if (e.KeyEvent.Key == Key.Enter)
        {
            CompletePrompt(_promptField.Text.ToString());
            e.Handled = true;
        }
        else if (e.KeyEvent.Key == Key.Esc)
        {
            CompletePrompt(null);
            e.Handled = true;
        }
    }

    private void CompletePrompt(string? value)
    {
        if (_promptTcs != null)
        {
            _promptTcs.TrySetResult(value);
            _promptTcs = null;
        }

        if (_promptLabel.SuperView != null)
        {
            Root.Remove(_promptLabel);
            Root.Remove(_promptField);
        }

        _listView.SetFocus();
    }

    private void UpdateFooter()
    {
        _footer.Text = BuildFooter();
    }
}
