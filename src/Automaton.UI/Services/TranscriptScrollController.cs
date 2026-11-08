using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Runtime.CompilerServices;
using Automaton.Core.Services;

namespace Automaton.UI.Services;

/// <summary>Follows explicit content updates with bounded layout passes. Passive layout never initiates a scroll.</summary>
public sealed class TranscriptScrollController : IDisposable
{
    private const int MaxLayoutPasses = 4;
    private const int MaxLateGrowthFollows = 12;
    private int _lateGrowthFollows;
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

    // Diagnostics for "the chat bounces back up" (syslog prefix [CHATSCROLL]): the last
    // position seen, and when the user last asked to move up, so an upward move nobody
    // asked for can be named with whatever was happening at the time.
    private const double BounceThreshold = 20;
    private static readonly TimeSpan UserUpWindow = TimeSpan.FromMilliseconds(600);
    private double _lastOffset;
    private double _lastExtent;
    private DateTime _lastUserUpUtc = DateTime.MinValue;
    private string _lastAction = "none";

    public bool FollowTail { get; private set; } = true;

    public TranscriptScrollController(ScrollViewer scroller, Action<double, bool, bool, bool, bool> save)
    {
        _scroller = scroller ?? throw new ArgumentNullException(nameof(scroller));
        _save = save ?? throw new ArgumentNullException(nameof(save));
        _scroller.ScrollChanged += OnScrollChanged;
        _scroller.LayoutUpdated += OnLayoutUpdated;
        _scroller.AddHandler(InputElement.PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel, true);
        _scroller.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, true);
        _scroller.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, true);
        _scroller.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel, true);
        _scroller.AddHandler(InputElement.ScrollGestureEvent, OnScrollGesture, RoutingStrategies.Tunnel, true);
    }

    public void Restore(bool followTail, double offset, [CallerMemberName] string caller = "")
    {
        AutomatonDebug.Log($"[CHATSCROLL] Restore: from {caller}, followTail={followTail}, offset={offset:F0}, now at {Describe()}");
        _lastAction = $"Restore({caller})";
        _scrollbarPointer = null;
        _version++;
        _queued = false;
        FollowTail = followTail;
        _restoreOffset = followTail ? null : offset;
        _remainingPasses = MaxLayoutPasses;
        _lateGrowthFollows = 0;
        _waitingForLayout = false;
        QueueLayoutScroll();
    }

    public void RequestFollow()
    {
        if (FollowTail && _scrollbarPointer == null)
        {
            _lateGrowthFollows = 0;
            _remainingPasses = MaxLayoutPasses;
            _waitingForLayout = false;
            QueueLayoutScroll();
        }
    }

    public void Follow([CallerMemberName] string caller = "")
    {
        AutomatonDebug.Log($"[CHATSCROLL] Follow: from {caller}, was following={FollowTail}, now at {Describe()}");
        _lastAction = $"Follow({caller})";
        _scrollbarPointer = null;
        _version++;
        _queued = false;
        _remainingPasses = MaxLayoutPasses;
        _waitingForLayout = false;
        FollowTail = true;
        _lateGrowthFollows = 0;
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
            _lastUserUpUtc = DateTime.UtcNow;
            FollowTail = DistanceFromBottom <= 32;
            Publish();
        }, DispatcherPriority.Background);
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y > 0)
        {
            _lastUserUpUtc = DateTime.UtcNow;
        }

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
            // A drag on the scrollbar can go either way; never report it as a bounce.
            _lastUserUpUtc = DateTime.UtcNow.AddDays(1);
            _scrollbarPointer = e.Pointer;
            StopFollowing();
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.PageUp or Key.Home or Key.Up)
        {
            _lastUserUpUtc = DateTime.UtcNow;
        }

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

    private void OnScrollGesture(object? sender, ScrollGestureEventArgs e)
    {
        if (e.Delta.Y < 0)
        {
            _lastUserUpUtc = DateTime.UtcNow;
        }

        StopFollowing();
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (_applying || !_scroller.IsEffectivelyVisible || _scroller.Viewport.Height <= 0)
        {
            return;
        }

        if (_remainingPasses <= 0)
        {
            ResumeFollowAfterLateGrowth();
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
                _lateGrowthFollows = 0;
                return;
            }
        }

        QueueLayoutScroll();
    }

    /// <summary>
    /// A bubble can change height after the bounded follow has finished: a screenshot that
    /// decodes late, a tool block that expands, Markdown that re-flows. In the virtual panel
    /// that also changes its guess at the height of every unmeasured bubble, by tens of
    /// thousands of pixels in a long chat, and left the view in the middle of the chat while it
    /// still meant to follow (the bounce, syslog 8 Nov 2026). While following and not being
    /// dragged, a layout that leaves the view off the bottom starts another bounded follow.
    /// Back-to-back ones are capped, so an estimate that never settles cannot scroll forever.
    /// </summary>
    private void ResumeFollowAfterLateGrowth()
    {
        if (!FollowTail || _scrollbarPointer != null || _queued || _disposed || DistanceFromBottom <= 1)
        {
            return;
        }

        if (_lateGrowthFollows >= MaxLateGrowthFollows)
        {
            if (_lateGrowthFollows == MaxLateGrowthFollows)
            {
                _lateGrowthFollows++;
                AutomatonDebug.LogWarning($"[CHATSCROLL] ResumeFollowAfterLateGrowth: gave up after {MaxLateGrowthFollows} corrections in a row; {Describe()}");
            }

            return;
        }

        _lateGrowthFollows++;
        AutomatonDebug.Log($"[CHATSCROLL] ResumeFollowAfterLateGrowth: off the bottom by {DistanceFromBottom:F0} after the content changed; following again ({_lateGrowthFollows}/{MaxLateGrowthFollows}), {Describe()}");
        _remainingPasses = MaxLayoutPasses;
        _waitingForLayout = false;
        QueueLayoutScroll();
    }

    private double DistanceFromBottom => Math.Max(0, _scroller.Extent.Height - _scroller.Viewport.Height - _scroller.Offset.Y);

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        ReportUnaskedUpwardMove();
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
            _lastAction = FollowTail ? "layout pass: ScrollToEnd" : _restoreOffset is { } target ? $"layout pass: restore to {target:F0}" : "layout pass: nothing";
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

    /// <summary>
    /// Logs the transcript moving up when the user did not ask it to: the symptom of the
    /// "scrolls down a bit, then bounces back up" bug. Names what moved it if this controller
    /// did, and otherwise the extent change that came with it (the virtual panel re-estimating,
    /// or the list being rebuilt).
    /// </summary>
    private void ReportUnaskedUpwardMove()
    {
        var offset = _scroller.Offset.Y;
        var extent = _scroller.Extent.Height;
        var moved = offset - _lastOffset;
        var previousOffset = _lastOffset;
        var previousExtent = _lastExtent;
        _lastOffset = offset;
        _lastExtent = extent;
        if (moved > -BounceThreshold || DateTime.UtcNow - _lastUserUpUtc < UserUpWindow)
        {
            return;
        }

        var panel = (_scroller.Content as ItemsControl)?.ItemsPanelRoot;
        var count = (_scroller.Content as ItemsControl)?.ItemCount ?? -1;
        var focused = TopLevel.GetTopLevel(_scroller)?.FocusManager?.GetFocusedElement();
        AutomatonDebug.LogWarning($"[CHATSCROLL] moved UP without the user: offset {previousOffset:F0} -> {offset:F0} ({moved:F0}), extent {previousExtent:F0} -> {extent:F0}, viewport {_scroller.Viewport.Height:F0}, applying={_applying}, followTail={FollowTail}, last action='{_lastAction}', panel={panel?.GetType().Name ?? "none"}, items={count}, focus={focused?.GetType().Name ?? "none"}");
    }

    private string Describe() =>
        $"offset={_scroller.Offset.Y:F0} extent={_scroller.Extent.Height:F0} viewport={_scroller.Viewport.Height:F0}";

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
