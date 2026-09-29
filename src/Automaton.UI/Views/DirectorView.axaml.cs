using System;
using System.Collections.Specialized;
using Automaton.Core.Services;
using Automaton.UI.ViewModels;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Automaton.UI.Views;

public partial class DirectorView : UserControl
{
    /// <summary>How near the bottom counts as "at the bottom", so a pixel of rounding does not stop the follow.</summary>
    private const double BottomEpsilon = 32.0;

    /// <summary>
    /// True while the conversation should follow new lines: it starts true, turns false when the
    /// person scrolls up to read, and true again when they scroll back to the bottom.
    /// </summary>
    private bool _followBottom = true;

    private DirectorViewModel? _viewModel;

    public DirectorView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>Watches the transcript the view is showing, so a new line can be scrolled to.</summary>
    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.Transcript.CollectionChanged -= OnTranscriptChanged;
        }

        _viewModel = DataContext as DirectorViewModel;
        if (_viewModel == null)
        {
            return;
        }

        _viewModel.Transcript.CollectionChanged += OnTranscriptChanged;
        _followBottom = true;
        ScrollToEndAfterLayout();
    }

    /// <summary>
    /// A line was added. Scrolling here rather than only on growth matters once the transcript is
    /// full: the oldest line is dropped as the newest arrives, the height barely changes, and a
    /// view that only reacted to growth stopped short of the reply.
    /// </summary>
    private void OnTranscriptChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || !_followBottom)
        {
            return;
        }

        ScrollToEndAfterLayout();
    }

    /// <summary>
    /// Keeps the conversation pinned to its newest line while it grows, and notices the person
    /// scrolling: up stops the follow so an earlier message can be read, back to the bottom
    /// resumes it.
    /// </summary>
    private void OnTranscriptScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroller)
        {
            return;
        }

        var atBottom = scroller.Offset.Y >= scroller.Extent.Height - scroller.Viewport.Height - BottomEpsilon;
        var extentChanged = Math.Abs(e.ExtentDelta.Y) > 0.5;
        var userMoved = Math.Abs(e.OffsetDelta.Y) > 0.5 && !extentChanged;

        if (userMoved)
        {
            if (_followBottom != atBottom)
            {
                AutomatonDebug.Log($"DirectorView.OnTranscriptScrollChanged: follow {(atBottom ? "resumed" : "paused")} at {scroller.Offset.Y:0}/{scroller.Extent.Height:0}");
            }

            _followBottom = atBottom;
            return;
        }

        if (e.ExtentDelta.Y > 0 && _followBottom)
        {
            ScrollToEndAfterLayout();
        }
    }

    /// <summary>
    /// Scrolls to the end twice - at Background and then Render priority - because a new line's
    /// height is only final after the layout pass that the first post can run ahead of (as
    /// ChatView does).
    /// </summary>
    private void ScrollToEndAfterLayout()
    {
        Dispatcher.UIThread.Post(() => TranscriptScroller?.ScrollToEnd(), DispatcherPriority.Background);
        Dispatcher.UIThread.Post(() => TranscriptScroller?.ScrollToEnd(), DispatcherPriority.Render);
    }
}
