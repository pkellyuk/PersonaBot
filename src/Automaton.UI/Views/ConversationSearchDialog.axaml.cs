using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Automaton.Core.Services;
using Automaton.UI.ViewModels;

namespace Automaton.UI.Views;

/// <summary>
/// The Ctrl+Shift+F conversation search window: matching messages grouped by conversation on
/// the left, the selected conversation's full transcript on the right.
/// </summary>
public partial class ConversationSearchDialog : Window
{
    private ConversationSearchViewModel? _attachedViewModel;

    public ConversationSearchDialog()
        : this(new ConversationSearchViewModel())
    {
    }

    public ConversationSearchDialog(ConversationSearchViewModel viewModel)
    {
        AutomatonDebug.Log("ConversationSearchDialog.ctor: Entry");

        DataContext = viewModel;
        InitializeComponent();

        Attach(viewModel);

        Opened += OnDialogOpened;
        Closed += OnDialogClosed;
        KeyDown += OnDialogKeyDown;

        // A right-click on a row that is not part of the selection makes it the selection, so
        // the tag menu acts on what was clicked rather than on whatever was highlighted before.
        HitsTree?.AddHandler(PointerPressedEvent, OnHitsTreePointerPressed, RoutingStrategies.Tunnel);

        // Double-clicking a match or a conversation opens it in the main window.
        HitsTree?.AddHandler(DoubleTappedEvent, OnHitsTreeDoubleTapped, RoutingStrategies.Bubble);

        AutomatonDebug.Log("ConversationSearchDialog.ctor: Exiting");
    }

    public ConversationSearchViewModel? ViewModel => DataContext as ConversationSearchViewModel;

    /// <summary>
    /// Puts a term into the search box and runs it, used when the dialog is opened with the
    /// caller's current selection.
    /// </summary>
    public void PrimeQuery(string? query)
    {
        AutomatonDebug.Log($"ConversationSearchDialog.PrimeQuery: Entry - query='{query ?? "null"}'");

        if (string.IsNullOrWhiteSpace(query))
        {
            AutomatonDebug.Log("ConversationSearchDialog.PrimeQuery: Exit - blank query");
            return;
        }

        var viewModel = ViewModel;
        if (viewModel == null)
        {
            AutomatonDebug.Log("ConversationSearchDialog.PrimeQuery: Exit - no view model");
            return;
        }

        viewModel.Query = query.Trim();
        viewModel.SearchCommand.Execute(null);

        AutomatonDebug.Log("ConversationSearchDialog.PrimeQuery: Exiting");
    }

    private void Attach(ConversationSearchViewModel viewModel)
    {
        if (viewModel == null)
        {
            return;
        }

        if (_attachedViewModel != null)
        {
            _attachedViewModel.ScrollToMessageRequested -= OnScrollToMessageRequested;
            _attachedViewModel.CopyRequested -= OnCopyRequested;
        }

        _attachedViewModel = viewModel;
        _attachedViewModel.ScrollToMessageRequested += OnScrollToMessageRequested;
        _attachedViewModel.CopyRequested += OnCopyRequested;
    }

    private void OnHitsTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(HitsTree).Properties.IsRightButtonPressed)
        {
            return;
        }

        var item = (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true);
        var node = item?.DataContext;
        var viewModel = ViewModel;
        if (node == null || viewModel == null)
        {
            return;
        }

        if (viewModel.SelectedNodes.Contains(node))
        {
            return;
        }

        AutomatonDebug.Log($"ConversationSearchDialog.OnHitsTreePointerPressed: right-click selected a {node.GetType().Name}");
        HitsTree.SelectedItem = node;
    }

    private void OnHitsTreeDoubleTapped(object? sender, TappedEventArgs e)
    {
        var source = e.Source as Visual;

        // A double-click on a group's expander arrow is opening or closing the group, not the chat.
        if (source?.FindAncestorOfType<ToggleButton>(includeSelf: true) != null)
        {
            return;
        }

        var node = source?.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.DataContext;
        var viewModel = ViewModel;
        AutomatonDebug.Log($"ConversationSearchDialog.OnHitsTreeDoubleTapped: Entry - nodeType={node?.GetType().Name ?? "null"}");
        if (node == null || viewModel == null)
        {
            AutomatonDebug.Log("ConversationSearchDialog.OnHitsTreeDoubleTapped: Exit - no row under the pointer");
            return;
        }

        e.Handled = true;
        viewModel.OpenChatCommand.Execute(node);
        AutomatonDebug.Log("ConversationSearchDialog.OnHitsTreeDoubleTapped: Exiting");
    }

    private void OnDialogOpened(object? sender, EventArgs e)
    {
        AutomatonDebug.Log("ConversationSearchDialog.OnDialogOpened: Entry");

        QueryTextBox?.Focus();
        QueryTextBox?.SelectAll();

        AutomatonDebug.Log("ConversationSearchDialog.OnDialogOpened: Exiting");
    }

    private void OnDialogClosed(object? sender, EventArgs e)
    {
        AutomatonDebug.Log("ConversationSearchDialog.OnDialogClosed: Entry");

        if (_attachedViewModel != null)
        {
            _attachedViewModel.ScrollToMessageRequested -= OnScrollToMessageRequested;
            _attachedViewModel.CopyRequested -= OnCopyRequested;
            _attachedViewModel = null;
        }

        AutomatonDebug.Log("ConversationSearchDialog.OnDialogClosed: Exiting");
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        AutomatonDebug.Log("ConversationSearchDialog.OnDialogKeyDown: Escape pressed, closing");
        e.Handled = true;
        Close();
    }

    private void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        AutomatonDebug.Log("ConversationSearchDialog.OnQueryKeyDown: Enter pressed, running search");
        e.Handled = true;
        ViewModel?.SearchCommand.Execute(null);
    }

    /// <summary>
    /// Brings the matched message into view. The transcript ItemsControl does not virtualize,
    /// so every message has a container and can be scrolled to directly.
    /// </summary>
    private void OnScrollToMessageRequested(object? sender, TranscriptMessageViewModel? message)
    {
        AutomatonDebug.Log($"ConversationSearchDialog.OnScrollToMessageRequested: Entry - index={message?.Index ?? -1}");

        if (message == null)
        {
            TranscriptScroll?.ScrollToHome();
            AutomatonDebug.Log("ConversationSearchDialog.OnScrollToMessageRequested: Exit - no match, scrolled to top");
            return;
        }

        if (TranscriptItems == null)
        {
            AutomatonDebug.Log("ConversationSearchDialog.OnScrollToMessageRequested: Exit - transcript items control not ready");
            return;
        }

        var container = TranscriptItems.ContainerFromItem(message);
        if (container == null)
        {
            // Containers are created during layout; if this ran too early, fall back to the
            // top of the transcript rather than leaving the pane at an arbitrary offset.
            TranscriptScroll?.ScrollToHome();
            AutomatonDebug.Log("ConversationSearchDialog.OnScrollToMessageRequested: Exit - no container yet, scrolled to top");
            return;
        }

        container.BringIntoView();
        AutomatonDebug.Log("ConversationSearchDialog.OnScrollToMessageRequested: Exiting - brought container into view");
    }

    private void OnCopyRequested(object? sender, string text)
    {
        AutomatonDebug.Log($"ConversationSearchDialog.OnCopyRequested: Entry - length={text?.Length ?? 0}");

        if (string.IsNullOrEmpty(text))
        {
            AutomatonDebug.Log("ConversationSearchDialog.OnCopyRequested: Exit - nothing to copy");
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_WARNING, "[ConversationSearchDialog] No clipboard available");
            return;
        }

        _ = ClipboardExtensions.SetTextAsync(clipboard, text);
        AutomatonDebug.Log("ConversationSearchDialog.OnCopyRequested: Exiting");
    }
}
