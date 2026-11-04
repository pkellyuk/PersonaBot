using Automaton.Cli.Widgets;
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
internal sealed record PageListItem(string Text, object? Tag = null, string? Key = null)
{
    // gui.cs ListWrapper takes Substring(-1) for a zero-rune row. A single
    // display space preserves blank separators without changing their data.
    public override string ToString() => string.IsNullOrEmpty(Text) ? " " : Text;
}

/// <summary>
/// Base class for selectable list pages (Phase 3: Inbox, Goals, Devices).
/// A <see cref="ListView"/> whose rows come from <see cref="BuildItemsAsync"/>,
/// a one-line footer describing the page's keys plus a status message, and an
/// inline single-line prompt for text entry (used by the Goals page's "new
/// goal"). Escape closes back to chat; visible Actions/Refresh controls expose
/// operations through <see cref="HandleActionKey"/>. Replaces the read-only
/// text-page base for these pages so the CLI has no read-only page left
/// (spec §3.5).
/// </summary>
internal abstract class ListPageBase : IShellPage
{
    private readonly ListView _listView;
    private readonly Label _footer;
    private volatile string? _footerStatus;
    private bool _applyingRefreshRows;
    private readonly Label _promptLabel;
    private readonly TextField _promptField;
    private readonly Button _promptAccept;
    private readonly Button _promptCancel;
    private FrameView? _promptFrame;
    internal bool HasActiveDialog => _promptTcs != null || _details != null;
    internal View? ForegroundModalView => (View?)_details ?? (_promptTcs != null ? _promptField : null);
    internal bool ContainsForegroundModalView(View? view)
    {
        for (; view != null && view != Root; view = view.SuperView)
        {
            if (_details != null && ReferenceEquals(view, _details)) return true;
            // The inline prompt controls are siblings of its decorative frame.
            if (_promptTcs != null && (ReferenceEquals(view, _promptFrame) || ReferenceEquals(view, _promptField) ||
                ReferenceEquals(view, _promptLabel) || ReferenceEquals(view, _promptAccept) || ReferenceEquals(view, _promptCancel))) return true;
        }
        return false;
    }
    internal Func<bool>? CanUseBackgroundControls { get; set; }
    internal Func<bool>? CanUseDialogControls { get; set; }
    private bool BackgroundControlsAllowed => !HasActiveDialog && (CanUseBackgroundControls?.Invoke() ?? true);
    private bool DialogControlsAllowed => CanUseDialogControls?.Invoke() ?? true;
    private readonly List<PageListItem> _items = [];
    private int _refreshGeneration;
    private readonly object _refreshSync = new();
    private bool _refreshRunning, _refreshPending, _refreshUiQueued;
    private CancellationToken _refreshPendingToken;
    private Action? _refreshUiAction;
    private TaskCompletionSource? _refreshUiAck;
    private TaskCompletionSource? _refreshUiExecutingAck;
    private TaskCompletionSource? _refreshCompletion;
    internal Func<string, Func<CancellationToken, Task>, bool>? RefreshHost { get; set; }
    internal Task RefreshCompletion { get { lock (_refreshSync) return _refreshCompletion?.Task ?? Task.CompletedTask; } }
    private string? _requestedSelectionKey;
    private TaskCompletionSource<string?>? _promptTcs;
    private volatile bool _inputClosed;
    private volatile bool _active;
    private CancellationTokenSource _navigation = new();
    private Dialog? _details;
    private int _lastListWidth = -1, _lastListHeight = -1;
    private TaskCompletionSource? _detailsClosed;
    protected CancellationToken PageToken { get { lock (_refreshSync) return _navigation.Token; } }

    protected ListPageBase(string id, string title)
    {
        Id = id;
        Title = title;

        _listView = new ListView
        {
            X = 0,
            Y = 2,
            Width = Dim.Fill(),
            Height = Dim.Fill(2),
            ColorScheme = Colors.Base,
            CanFocus = true
        };
        _listView.SelectedItemChanged += _ => { if (!_applyingRefreshRows) _footerStatus = null; UpdateFooter(); };
        _listView.LayoutComplete += _ =>
        {
            var bounds = _listView.Bounds;
            if (_lastListWidth == bounds.Width && _lastListHeight == bounds.Height) return;
            _lastListWidth = bounds.Width; _lastListHeight = bounds.Height;
            if (bounds.Height > 0 && _listView.Source?.Count > 0) _listView.EnsureSelectedItemVisible();
        };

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
        _promptField = new CliTextField(string.Empty)
        {
            X = 26,
            Y = Pos.AnchorEnd(1),
            Width = Dim.Fill(1)
        };
        _promptField.KeyPress += OnPromptKeyPress;
        _promptAccept = new Button("OK") { X = 1, Y = Pos.AnchorEnd(2), ColorScheme = Colors.Dialog };
        _promptCancel = new Button("Cancel") { X = Pos.Right(_promptAccept) + 1, Y = Pos.AnchorEnd(2), ColorScheme = Colors.Dialog };
        _promptAccept.Clicked += () => { if (DialogControlsAllowed) CompletePrompt(_promptField.Text.ToString()); };
        _promptCancel.Clicked += () => { if (DialogControlsAllowed) CompletePrompt(null); };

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
        var actions = new Button("Actions") { X = 0, Y = 0, ColorScheme = Colors.Menu };
        var refresh = new Button("Refresh") { X = Pos.Right(actions) + 1, Y = 0 };
        var back = new Button("Back") { X = Pos.Right(refresh) + 1, Y = 0 };
        actions.Clicked += ShowActions;
        refresh.Clicked += () => { if (BackgroundControlsAllowed) Refresh(); };
        back.Clicked += () => { if (BackgroundControlsAllowed) CloseRequested?.Invoke(); };
        Root.Add(_listView, _footer, actions, refresh, back);
    }

    public string Id { get; }

    public string Title { get; }

    public View Root { get; }

    /// <summary>Raised when the user presses Esc so the shell can navigate back to chat.</summary>
    public event Action? CloseRequested;

    public void OnNavigatedTo()
    {
        lock (_refreshSync)
        {
            if (_inputClosed) return;
            _active = true;
            if (_navigation.IsCancellationRequested)
            {
                _navigation.Dispose();
                _navigation = new();
            }
        }
        Refresh();
    }

    public void OnNavigatedFrom()
    {
        _requestedSelectionKey = null;
        CancelRefreshes(close: false);
        CompletePrompt(null);
        CloseDetails();
    }

    public void FocusContent() => _listView.SetFocus();

    public bool HandleDialogKeys(View.KeyEventEventArgs args)
    {
        if (!DialogControlsAllowed) return false;
        if (_details != null)
        {
            args.Handled = true;
            if (args.KeyEvent.Key == Key.Esc) CloseDetails();
            else _details.ProcessKey(args.KeyEvent);
            return true;
        }
        if (_promptTcs == null) return false;
        args.Handled = true;
        if (KeyUtils.TryGetTabDirection(args.KeyEvent, out var backwards))
        {
            View[] controls = [_promptField, _promptAccept, _promptCancel];
            var index = Array.FindIndex(controls, control => control.HasFocus);
            if (index < 0) index = backwards ? 0 : controls.Length - 1;
            controls[(index + (backwards ? controls.Length - 1 : 1)) % controls.Length].SetFocus();
        }
        else if (args.KeyEvent.Key == Key.Enter) CompletePrompt(_promptCancel.HasFocus ? null : _promptField.Text.ToString());
        else if (args.KeyEvent.Key == Key.Esc) CompletePrompt(null);
        else if (_promptField.HasFocus) _promptField.ProcessKey(args.KeyEvent);
        return true;
    }

    public void HandleShellCommand(ShellCommand command)
    {
    }

    public virtual void SignalInputLoopEnd()
    {
        CancelRefreshes(close: true);
        _promptTcs?.TrySetResult(null);
    }

    public void HandleGlobalKeyFallback(View.KeyEventEventArgs args)
    {
        if (!BackgroundControlsAllowed) return;
        var key = args.KeyEvent.Key;

        if (key == Key.Esc)
        {
            args.Handled = true;
            CompletePrompt(null);
            CloseRequested?.Invoke();
            return;
        }

        if (key == Key.Enter && _listView.HasFocus) HandleActionKey(args);
    }

    /// <summary>Rebuilds the row list in the background and swaps it in on the UI thread.</summary>
    protected void RefreshWhenActive() => RequestRefresh(invalidate: true, onlyActive: true);
    protected void PollWhenActive() => RequestRefresh(invalidate: false, onlyActive: true);

    public void Refresh() => RequestRefresh(invalidate: true);

    private void CancelRefreshes(bool close)
    {
        CancellationTokenSource navigation;
        lock (_refreshSync)
        {
            _active = false; _inputClosed |= close; _refreshPending = false;
            _footerStatus = null;
            _refreshGeneration++; navigation = _navigation;
            _refreshUiAction = null;
            if (!ReferenceEquals(_refreshUiExecutingAck, _refreshUiAck)) _refreshUiAck?.TrySetResult();
        }
        try { navigation.Cancel(); }
        catch (AggregateException) { Automaton.Core.Services.AutomatonDebug.Log("[CLI page refresh] A navigation cancellation callback failed; reads are draining."); }
    }

    private void RequestRefresh(bool invalidate, bool onlyActive = false)
    {
        TaskCompletionSource completion;
        lock (_refreshSync)
        {
            if (_inputClosed || _navigation.IsCancellationRequested || onlyActive && !_active) return;
            if (invalidate) { _refreshGeneration++; _footerStatus = null; }
            _refreshPending = true; _refreshPendingToken = _navigation.Token;
            if (_refreshRunning) return;
            _refreshRunning = true; completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _refreshCompletion = completion;
            _ = completion.Task.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        if (RefreshHost is { } host)
        {
            if (!host("refresh CLI page " + Id, token => StartRefreshes(completion, token)))
            {
                lock (_refreshSync) { _refreshPending = false; _refreshRunning = false; completion.TrySetResult(); }
            }
        }
        else _ = StartRefreshes(completion, CancellationToken.None).ContinueWith(task =>
            Automaton.Core.Services.AutomatonDebug.Log("[CLI page refresh] " + task.Exception!.GetBaseException().GetType().Name),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private Task StartRefreshes(TaskCompletionSource completion, CancellationToken token)
    {
        // UI reads are independent work, including when triggered by a model's
        // Inbox/Calendar callback. Never borrow that turn's AsyncLocal budget.
        if (ExecutionContext.IsFlowSuppressed()) return Task.Run(() => RunRefreshesAsync(completion, token));
        using (ExecutionContext.SuppressFlow()) return Task.Run(() => RunRefreshesAsync(completion, token));
    }

    private async Task RunRefreshesAsync(TaskCompletionSource completion, CancellationToken hostToken)
    {
        try
        {
            while (true)
            {
                int generation; CancellationToken navigation;
                lock (_refreshSync)
                {
                    if (_inputClosed || hostToken.IsCancellationRequested || !_refreshPending)
                    { _refreshRunning = false; _refreshPending = false; completion.TrySetResult(); return; }
                    _refreshPending = false; generation = _refreshGeneration; navigation = _refreshPendingToken;
                }
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(navigation, hostToken);
                var token = lifetime.Token; List<PageListItem> items;
                try { token.ThrowIfCancellationRequested(); items = await BuildItemsAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { continue; }
                catch (Exception ex) { items = [new PageListItem("Failed to load: " + string.Concat(ex.Message.Select(c => char.IsControl(c) ? ' ' : c)))]; }
                await ApplyRefreshAsync(items, generation, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            lock (_refreshSync) { _refreshRunning = false; _refreshPending = false; completion.TrySetException(ex); }
            throw;
        }
    }

    private async Task ApplyRefreshAsync(List<PageListItem> items, int generation, CancellationToken token)
    {
        var loop = TuiApplication.MainLoop;
        if (loop == null) return;
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool post;
        lock (_refreshSync)
        {
            if (_inputClosed || generation != _refreshGeneration || token.IsCancellationRequested) return;
            _refreshUiAck = ack;
            _refreshUiAction = () =>
            {
                if (_inputClosed || generation != _refreshGeneration || token.IsCancellationRequested || !ReferenceEquals(loop, TuiApplication.MainLoop)) return;
                ApplyRefresh(items);
            };
            post = !_refreshUiQueued; _refreshUiQueued = true;
        }
        using var cancellation = token.Register(() =>
        {
            lock (_refreshSync) if (ReferenceEquals(_refreshUiAck, ack))
            {
                _refreshUiAction = null;
                if (!ReferenceEquals(_refreshUiExecutingAck, ack)) ack.TrySetResult();
            }
        });
        if (post) loop.Invoke(() =>
        {
            Action? action; TaskCompletionSource? currentAck;
            lock (_refreshSync)
            {
                action = _refreshUiAction; currentAck = _refreshUiAck;
                _refreshUiAction = null; _refreshUiQueued = false;
                _refreshUiExecutingAck = currentAck;
            }
            Exception? failure = null;
            try { action?.Invoke(); } catch (Exception ex) { failure = ex; }
            finally
            {
                lock (_refreshSync)
                {
                    _refreshUiExecutingAck = null;
                    if (failure == null) currentAck?.TrySetResult(); else currentAck?.TrySetException(failure);
                }
            }
        });
        await ack.Task.ConfigureAwait(false);
        lock (_refreshSync) if (ReferenceEquals(_refreshUiAck, ack)) _refreshUiAck = null;
    }

    private void ApplyRefresh(List<PageListItem> items)
    {
        _applyingRefreshRows = true;
        try { ApplyRefreshRows(items); }
        finally { _applyingRefreshRows = false; }
    }

    private void ApplyRefreshRows(List<PageListItem> items)
    {
        var selectedKey = _requestedSelectionKey ?? SelectedItem?.Key;
        _requestedSelectionKey = null;
        _items.Clear();
        _items.AddRange(items);
        _listView.SetSource(_items);
        if (selectedKey != null)
        {
            var restored = _items.FindIndex(item => item.Key == selectedKey);
            if (restored >= 0) _listView.SelectedItem = restored;
        }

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
    }

    /// <summary>
    /// Requests stable-identity selection after the next refresh, avoiding row-index races.
    /// </summary>
    protected void RequestSelection(string key)
    {
        _requestedSelectionKey = key;
        Refresh();
    }

    /// <summary>Shows the prompt on the UI thread; resolves when accepted or cancelled.</summary>
    public Task<string?> PromptForTextAsync(string label, string? initialText = null)
    {
        if (_inputClosed) return Task.FromResult<string?>(null);
        CompletePrompt(null);

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _promptTcs = tcs;
        _promptLabel.Text = label;
        _promptField.Text = initialText == null ? string.Empty : string.Concat(initialText.Select(character => char.IsControl(character) ? '�' : character));

        if (_promptLabel.SuperView == null)
        {
            _promptFrame = new FrameView("Input") { X = 0, Y = Pos.AnchorEnd(6), Width = Dim.Fill(), Height = 6, ColorScheme = Colors.Dialog, CanFocus = false };
            _promptLabel.X = 1; _promptLabel.Y = Pos.AnchorEnd(5); _promptLabel.Width = Dim.Fill(1); _promptLabel.Height = 2; _promptLabel.ColorScheme = Colors.Dialog;
            _promptField.X = 1; _promptField.Y = Pos.AnchorEnd(3); _promptField.Width = Dim.Fill(1); _promptField.ColorScheme = Colors.Dialog;
            _listView.Height = Dim.Fill(7); _footer.Y = Pos.AnchorEnd(7);
            Root.Add(_promptFrame, _promptLabel, _promptField, _promptAccept, _promptCancel);
        }

        _promptField.SetFocus();
        return tcs.Task;
    }

    /// <summary>Requests page input from continuations without touching controls off the UI thread.</summary>
    protected async Task<string?> PromptOnUiAsync(string label, CancellationToken token, string? initialText = null)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => result.TrySetCanceled(token));
        var loop = TuiApplication.MainLoop;
        if (loop == null) return null;
        loop.Invoke(() =>
        {
            if (_inputClosed || token.IsCancellationRequested) return;
            _ = ForwardAsync(PromptForTextAsync(label, initialText));
        });
        return await result.Task.ConfigureAwait(false);

        async Task ForwardAsync(Task<string?> waiting)
        {
            try { result.TrySetResult(await waiting.ConfigureAwait(false)); }
            catch (Exception ex) { result.TrySetException(ex); }
        }
    }

    protected void ShowDetailsOnUi(string title, string text, CancellationToken token, IReadOnlyList<(string Title, Action Handler)>? actions = null)
        => TuiApplication.MainLoop?.Invoke(() => OpenDetails(title, text, token, actions: actions));

    protected async Task ShowDetailsAndWaitAsync(string title, string text, CancellationToken token)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => closed.TrySetCanceled(token));
        var loop = TuiApplication.MainLoop;
        if (loop == null) return;
        loop.Invoke(() => OpenDetails(title, text, token, closed));
        await closed.Task.ConfigureAwait(false);
    }

    protected async Task<string?> ChooseOnUiAsync(string title, IReadOnlyList<string> choices, CancellationToken token)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => closed.TrySetCanceled(token));
        var loop = TuiApplication.MainLoop;
        if (loop == null) return null;
        string? result = null;
        loop.Invoke(() =>
        {
            if (_inputClosed || token.IsCancellationRequested) { closed.TrySetCanceled(token); return; }
            CloseDetails(); _detailsClosed = closed;
            var select = new Button("Select"); var cancel = new Button("Cancel") { IsDefault = true };
            var dialog = new Dialog(title, select, cancel) { Width = Dim.Percent(95), Height = Dim.Percent(85), ColorScheme = Colors.Dialog };
            _details = dialog;
            select.X = 0; select.Y = Pos.AnchorEnd(1); cancel.X = Pos.Right(select) + 1; cancel.Y = Pos.AnchorEnd(1);
            var list = new ListView(choices.ToList()) { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(2), ColorScheme = Colors.Dialog };
            void Select()
            {
                if (!ReferenceEquals(_details, dialog) || !DialogControlsAllowed || list.SelectedItem < 0 || list.SelectedItem >= choices.Count) return;
                result = choices[list.SelectedItem]; CloseDetails();
            }
            select.Clicked += Select; list.OpenSelectedItem += _ => Select();
            cancel.Clicked += () => { if (ReferenceEquals(_details, dialog) && DialogControlsAllowed) CloseDetails(); };
            dialog.Add(list); LayoutDialogButtons(dialog, [select, cancel], list); Root.Add(dialog); list.SetFocus();
        });
        await closed.Task.ConfigureAwait(false);
        return result;
    }

    protected async Task<bool> ConfirmDetailsAndWaitAsync(string title, string text, string confirmTitle, CancellationToken token)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => closed.TrySetCanceled(token));
        var loop = TuiApplication.MainLoop;
        if (loop == null) return false;
        var confirmed = false;
        loop.Invoke(() => OpenDetails(title, text, token, closed,
            [(confirmTitle, () => { confirmed = true; CloseDetails(); })], "Cancel"));
        await closed.Task.ConfigureAwait(false);
        return confirmed;
    }

    private void OpenDetails(string title, string text, CancellationToken token, TaskCompletionSource? closed = null, IReadOnlyList<(string Title, Action Handler)>? actions = null, string closeTitle = "Close")
    {
        if (_inputClosed || token.IsCancellationRequested) { closed?.TrySetCanceled(); return; }
        CloseDetails();
        _detailsClosed = closed;
        var close = new Button(closeTitle) { IsDefault = closeTitle == "Cancel" };
        var buttons = new List<Button>();
        foreach (var action in actions ?? [])
        {
            var button = new Button(action.Title);
            button.Clicked += () => { if (DialogControlsAllowed) action.Handler(); }; buttons.Add(button);
        }
        buttons.Add(close);
        _details = new Dialog(title, buttons.ToArray()) { Width = Dim.Percent(95), Height = Dim.Percent(85) };
        var content = new TextView { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(2), ReadOnly = true, WordWrap = true, AllowsTab = false, ColorScheme = CliTheme.DialogTextScheme, Text = text };
        close.Clicked += () => { if (DialogControlsAllowed) CloseDetails(); };
        _details.Add(content); LayoutDialogButtons(_details, buttons, content);
        Root.Add(_details);
        if (closeTitle == "Cancel") close.SetFocus(); else content.SetFocus();
    }

    private static void LayoutDialogButtons(Dialog dialog, IReadOnlyList<Button> buttons, View content)
    {
        var lastWidth = -1;
        dialog.LayoutComplete += _ =>
        {
            var width = buttons[0].SuperView?.Bounds.Width ?? 0;
            if (width <= 0 || width == lastWidth || buttons.Any(button => button.Frame.Width <= 0)) return;
            lastWidth = width;
            var positions = new List<(Button Button, int Column, int Row)>(); var column = 0; var row = 0;
            foreach (var button in buttons)
            {
                if (column > 0 && column + button.Frame.Width > width) { column = 0; row++; }
                positions.Add((button, column, row)); column += button.Frame.Width + 1;
            }
            foreach (var position in positions) { position.Button.X = position.Column; position.Button.Y = Pos.AnchorEnd(row - position.Row + 1); }
            content.Height = Dim.Fill(row + 2);
            dialog.LayoutSubviews();
        };
    }

    private void CloseDetails()
    {
        if (_details == null) return;
        Root.Remove(_details);
        _details.Dispose();
        _details = null;
        _detailsClosed?.TrySetResult();
        _detailsClosed = null;
        _listView.SetFocus();
    }

    /// <summary>Produces the page's rows.</summary>
    protected abstract Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken);

    /// <summary>Footer hint listing the page's keys and any selection context.</summary>
    protected virtual string BuildFooter() => "Tab changes controls. Actions lists operations for the selection.";

    /// <summary>Routes a key the base did not claim to the page's actions.</summary>
    protected virtual void HandleActionKey(View.KeyEventEventArgs args)
    {
    }

    protected virtual IReadOnlyList<PageAction> GetActions() => PageActions.For(Id);
    protected virtual void HandleMenuAction(Key key, PageListItem? selection)
        => HandleActionKey(new View.KeyEventEventArgs(new KeyEvent(key, new KeyModifiers())));

    /// <summary>The currently selected row, or null when the list is empty.</summary>
    protected PageListItem? SelectedItem =>
        _listView.SelectedItem >= 0 && _listView.SelectedItem < _items.Count
            ? _items[_listView.SelectedItem]
            : null;

    /// <summary>Sets the footer text (used for status messages after an action).</summary>
    protected void SetFooter(string text)
    {
        if (_inputClosed) return;
        _footerStatus = text;
        var mainLoop = TuiApplication.MainLoop;
        if (mainLoop == null)
        {
            _footer.Text = text;
            return;
        }

        mainLoop.Invoke(() =>
        {
            if (_inputClosed || _footerStatus != text) return;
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
        if (!DialogControlsAllowed) { e.Handled = true; return; }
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

        // Transfer focus while the prompt controls still belong to the view.
        // Removing a focused Terminal.Gui view retains its HasFocus flag;
        // these reused buttons would otherwise keep a stale focus highlight.
        _listView.SetFocus();
        if (_promptLabel.SuperView != null)
        {
            Root.Remove(_promptLabel);
            Root.Remove(_promptField);
            Root.Remove(_promptAccept); Root.Remove(_promptCancel);
            if (_promptFrame != null) { Root.Remove(_promptFrame); _promptFrame.Dispose(); _promptFrame = null; }
            _listView.Height = Dim.Fill(2); _footer.Y = Pos.AnchorEnd(2);
        }
    }

    private void UpdateFooter()
    {
        _footer.Text = _footerStatus ?? (Id is "search" or "history"
            ? BuildFooter().Split('|')[0]
            : BuildFooter());
    }

    private void ShowActions()
    {
        if (_inputClosed || !BackgroundControlsAllowed) return;
        CloseDetails();
        var actions = GetActions();
        var selection = SelectedItem;
        var open = new Button("OK") { IsDefault = true };
        var close = new Button("Back");
        _details = new Dialog($"{Title} — Actions", open, close)
        { Width = Dim.Percent(90), Height = Dim.Percent(80), ColorScheme = Colors.Dialog };
        open.X = 0; open.Y = Pos.AnchorEnd(1);
        close.X = Pos.Right(open) + 1; close.Y = Pos.AnchorEnd(1);
        var menu = _details;
        var list = new ListView(actions.Select(action => action.Title).ToList())
        { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(2), ColorScheme = Colors.Dialog };
        void InvokeSelected()
        {
            if (!ReferenceEquals(_details, menu) || !DialogControlsAllowed) return;
            var index = list.SelectedItem;
            if (index < 0 || index >= actions.Count) return;
            var key = actions[index].Key;
            CloseDetails();
            HandleMenuAction(key, selection);
        }
        open.Clicked += InvokeSelected;
        list.OpenSelectedItem += _ => InvokeSelected();
        close.Clicked += () => { if (DialogControlsAllowed) CloseDetails(); };
        _details.Add(list); Root.Add(_details); list.SetFocus();
    }
}
