using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Automaton.UI.Services;

/// <summary>Follows explicit content updates with bounded layout passes. Passive layout never initiates a scroll.</summary>
public sealed class TranscriptScrollController : IDisposable
{
    private const int MaxLayoutPasses = 4;
    private readonly ScrollViewer _scroller;
    private readonly Action<double, bool, bool, bool, bool> _save;
    private bool _queued;
    private bool _applying;
    private bool _disposed;
    private int _version;
    private double? _restoreOffset;
    private int _remainingPasses;
    private bool _waitingForLayout;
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
        _remainingPasses = MaxLayoutPasses;
        _waitingForLayout = false;
        QueueLayoutScroll();
    }

    public void RequestFollow()
    {
        if (FollowTail && _scrollbarPointer == null)
        {
            _remainingPasses = MaxLayoutPasses;
            _waitingForLayout = false;
            QueueLayoutScroll();
        }
    }

    public void Follow()
    {
        _scrollbarPointer = null;
        _version++;
        _queued = false;
        _remainingPasses = MaxLayoutPasses;
        _waitingForLayout = false;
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
        _remainingPasses = 0;
        _waitingForLayout = false;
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
        }, DispatcherPriority.Background);
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && (e.Delta.Y > 0 || (e.Delta.Y < 0 && DistanceFromBottom > 32)))
        {
            _scrollbarPointer = null;
            StopFollowing();
            if (e.Delta.Y < 0)
            {
                ResumeFollowingAfterUserScroll();
            }
        }
    }

    private void ResumeFollowingAfterUserScroll()
    {
        var version = _version;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && version == _version && _scrollbarPointer == null)
            {
                FollowTail = DistanceFromBottom <= 32;
                Publish();
            }
        }, DispatcherPriority.Background);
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
            _scrollbarPointer = null;
            StopFollowing();
            if (e.Key is Key.PageDown or Key.End or Key.Down)
            {
                ResumeFollowingAfterUserScroll();
            }
        }
    }

    private void OnScrollGesture(object? sender, ScrollGestureEventArgs e) => StopFollowing();

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (_applying || _remainingPasses <= 0 || !_scroller.IsEffectivelyVisible || _scroller.Viewport.Height <= 0)
        {
            return;
        }

        // One bounded content request may span several real layout passes while the
        // virtual panel refines its estimates. Never replenish that budget here.
        if (_waitingForLayout)
        {
            _waitingForLayout = false;
            var restored = _restoreOffset is { } offset
                && Math.Abs(_scroller.Offset.Y - Math.Clamp(offset, 0,
                    Math.Max(0, _scroller.Extent.Height - _scroller.Viewport.Height))) <= 1;
            if ((FollowTail && DistanceFromBottom <= 1) || (!FollowTail && restored))
            {
                _remainingPasses = 0;
                _restoreOffset = null;
                return;
            }
        }

        QueueLayoutScroll();
    }

    private double DistanceFromBottom => Math.Max(0, _scroller.Extent.Height - _scroller.Viewport.Height - _scroller.Offset.Y);

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!_applying && _scroller.IsEffectivelyVisible)
        {
            // Observe position only. Scrolling in response to this event feeds the
            // virtual panel's changing height estimates back into another scroll.
            Publish();
        }
    }

    private void QueueLayoutScroll()
    {
        if (_queued || _disposed || _remainingPasses <= 0)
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

            _remainingPasses--;
            _waitingForLayout = true;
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
                }
            }
            finally
            {
                _applying = false;
            }

            if (_remainingPasses == 0)
            {
                _restoreOffset = null;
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
