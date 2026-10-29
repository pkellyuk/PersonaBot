using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Automaton.UI.Services;

/// <summary>Keeps a virtualized transcript pinned through delayed layout without overriding reading position.</summary>
public sealed class TranscriptScrollController : IDisposable
{
    private readonly ScrollViewer _scroller;
    private readonly Action<double, bool, bool, bool, bool> _save;
    private bool _queued;
    private bool _applying;
    private bool _disposed;
    private int _version;
    private double? _restoreOffset;
    private IPointer? _scrollbarPointer;

    public bool FollowTail { get; private set; } = true;

    public TranscriptScrollController(ScrollViewer scroller, Action<double, bool, bool, bool, bool> save)
    {
        _scroller = scroller;
        _save = save;
        _scroller.ScrollChanged += OnScrollChanged;
        _scroller.LayoutUpdated += OnLayoutUpdated;
        _scroller.AddHandler(InputElement.PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel, true);
        _scroller.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, true);
        _scroller.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, true);
        _scroller.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel, true);
        _scroller.AddHandler(InputElement.ScrollGestureEvent, OnScrollGesture, RoutingStrategies.Tunnel, true);
    }

    public void Restore(bool followTail, double offset)
    {
        _scrollbarPointer = null;
        _version++;
        _queued = false;
        FollowTail = followTail;
        _restoreOffset = followTail ? null : offset;
        QueueLayoutScroll();
    }

    public void RequestFollow()
    {
        if (FollowTail)
        {
            QueueLayoutScroll();
        }
    }

    public void Follow()
    {
        FollowTail = true;
        _restoreOffset = null;
        Publish();
        QueueLayoutScroll();
    }

    private void StopFollowing()
    {
        if (_scroller.Extent.Height <= _scroller.Viewport.Height)
        {
            return;
        }

        _version++;
        _queued = false;
        _restoreOffset = null;
        FollowTail = false;
        Publish();
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _scrollbarPointer))
        {
            return;
        }

        var version = _version;
        // Thumb/ScrollViewer handlers (including deferred scrolling) apply the final
        // offset after this tunnelling handler. Keep following disabled until then.
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || version != _version)
            {
                return;
            }

            _scrollbarPointer = null;
            FollowTail = DistanceFromBottom <= 32;
            Publish();
            if (FollowTail)
            {
                QueueLayoutScroll();
            }
        }, DispatcherPriority.Background);
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && (e.Delta.Y > 0 || (e.Delta.Y < 0 && DistanceFromBottom > 32)))
        {
            StopFollowing();
        }
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if ((e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<ScrollBar>()
            .Any(bar => bar.Orientation == Avalonia.Layout.Orientation.Vertical) == true)
        {
            _scrollbarPointer = e.Pointer;
            StopFollowing();
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.PageUp or Key.Home or Key.Up
            || (e.Key is Key.PageDown or Key.End or Key.Down && DistanceFromBottom > 32))
        {
            StopFollowing();
        }
    }

    private void OnScrollGesture(object? sender, ScrollGestureEventArgs e) => StopFollowing();

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (_applying)
        {
            return;
        }

        // Only a saved reading position can need an initial layout retry. Following
        // reacts to ScrollChanged geometry, not every unrelated layout in the app.
        if (_restoreOffset.HasValue && _scroller.IsEffectivelyVisible && _scroller.Viewport.Height > 0)
        {
            QueueLayoutScroll();
        }
    }

    private double DistanceFromBottom => Math.Max(0, _scroller.Extent.Height - _scroller.Viewport.Height - _scroller.Offset.Y);

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_applying || !_scroller.IsEffectivelyVisible)
        {
            return;
        }

        if (_scrollbarPointer != null)
        {
            FollowTail = false;
            Publish();
            return;
        }

        if (_restoreOffset.HasValue)
        {
            QueueLayoutScroll();
            return;
        }

        // Virtualization can change offset AND extent in the same event. Neither
        // an anchor correction nor a resized composer is evidence that the user scrolled up.
        var layoutChanged = e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0;
        if (!layoutChanged && !_queued && !FollowTail)
        {
            FollowTail = DistanceFromBottom <= 32;
        }

        Publish();
        if (FollowTail && (layoutChanged || DistanceFromBottom > 1))
        {
            QueueLayoutScroll();
        }
    }

    private void QueueLayoutScroll()
    {
        if (_queued || _disposed)
        {
            return;
        }

        _queued = true;
        var version = _version;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || version != _version)
            {
                return;
            }

            _queued = false;
            if (!_scroller.IsEffectivelyVisible || _scroller.Viewport.Height <= 0)
            {
                return;
            }

            _applying = true;
            try
            {
                if (FollowTail)
                {
                    // Let the panel realize its new viewport in the normal layout pass.
                    // ScrollIntoView forces synchronous layout and can repeatedly rebuild
                    // large Markdown bubbles, starving input on a long conversation.
                    _scroller.ScrollToEnd();
                }
                else if (_restoreOffset is { } offset)
                {
                    _scroller.Offset = new Vector(_scroller.Offset.X,
                        Math.Clamp(offset, 0, Math.Max(0, _scroller.Extent.Height - _scroller.Viewport.Height)));
                    _restoreOffset = null;
                }
            }
            finally
            {
                _applying = false;
            }

            Publish();
        }, DispatcherPriority.Background);
    }

    private void Publish()
    {
        var hasScroll = _scroller.Extent.Height > _scroller.Viewport.Height;
        var atTop = _scroller.Offset.Y <= 1;
        _save(_scroller.Offset.Y, FollowTail, atTop, !FollowTail && hasScroll, !atTop && hasScroll);
    }

    public void Dispose()
    {
        _disposed = true;
        _version++;
        _scroller.ScrollChanged -= OnScrollChanged;
        _scroller.LayoutUpdated -= OnLayoutUpdated;
        _scroller.RemoveHandler(InputElement.PointerWheelChangedEvent, OnWheel);
        _scroller.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
        _scroller.RemoveHandler(InputElement.PointerReleasedEvent, OnPointerReleased);
        _scroller.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        _scroller.RemoveHandler(InputElement.ScrollGestureEvent, OnScrollGesture);
    }
}
