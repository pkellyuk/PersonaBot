using System;
using Automaton.Core.Services;
using Automaton.UI.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace Automaton.UI.Views;

/// <summary>
/// The Group chat page. Code-behind only for what bindings cannot do: the composer's keys,
/// keeping the transcript scrolled to the newest line, and the clipboard.
/// </summary>
public partial class GroupChatView : UserControl
{
    /// <summary>Within this many pixels of the bottom counts as "reading the newest lines".</summary>
    private const double StickToBottomSlack = 80;

    private GroupChatViewModel? _viewModel;
    private ScrollViewer? _scroller;
    private TextBox? _composer;

    public GroupChatView()
    {
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
        _scroller = this.FindControl<ScrollViewer>("TranscriptScroller");
        _composer = this.FindControl<TextBox>("Composer");

        // Tunnelling, so Enter is seen before the TextBox inserts a new line.
        _composer?.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel != null)
        {
            _viewModel.ScrollToEndRequested -= OnScrollToEndRequested;
            _viewModel.CopyRequested -= OnCopyRequested;
        }

        _viewModel = DataContext as GroupChatViewModel;
        if (_viewModel != null)
        {
            _viewModel.ScrollToEndRequested += OnScrollToEndRequested;
            _viewModel.CopyRequested += OnCopyRequested;
        }
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel == null)
        {
            return;
        }

        if (e.Key == Key.Tab && _viewModel.HasMentionSuggestions)
        {
            if (_viewModel.AcceptMention(null))
            {
                e.Handled = true;
                MoveCaretToEnd();
            }

            return;
        }

        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            if (_viewModel.SendCommand.CanExecute(null))
            {
                _viewModel.SendCommand.Execute(null);
            }
        }
    }

    private void MoveCaretToEnd()
    {
        if (_composer == null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => _composer.CaretIndex = _composer.Text?.Length ?? 0);
    }

    private void OnScrollToEndRequested()
    {
        if (_scroller == null)
        {
            return;
        }

        // Only when Operator is already at the bottom: reading back up is not interrupted.
        var atBottom = _scroller.Offset.Y >= _scroller.Extent.Height - _scroller.Viewport.Height - StickToBottomSlack;
        if (!atBottom && _scroller.Extent.Height > 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => _scroller.ScrollToEnd(), DispatcherPriority.Background);
    }

    private async void OnCopyRequested(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null)
            {
                AutomatonDebug.LogWarning("[GROUPCHAT] GroupChatView.OnCopyRequested: no clipboard");
                return;
            }

            await clipboard.SetTextAsync(text);
            AutomatonDebug.Log($"[GROUPCHAT] GroupChatView.OnCopyRequested: copied {text.Length} char(s)");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[GROUPCHAT] GroupChatView.OnCopyRequested: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
