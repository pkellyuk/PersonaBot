using System.Drawing;
using System.Runtime.Versioning;

namespace Automaton.Core.Services.ComputerUse;

/// <summary>
/// Holds the state of one period of desktop control: whether control is granted, what
/// region the model is currently looking at, and the label-to-screen-point map for
/// that view.
///
/// The label map is the reason this is stateful. The model names a label, never a
/// coordinate, so the only place a label can be turned back into a pixel is here —
/// and only against the view that produced it. A label from a stale view resolves to
/// a point that has moved, which is exactly the class of misclick this whole design
/// exists to avoid.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ComputerUseSession : IDisposable
{
    /// <summary>
    /// Chord that revokes control immediately. Polled rather than registered as a
    /// hotkey because <c>RegisterHotKey</c> and low-level hooks both need a message
    /// pump, which a headless host process does not have.
    ///
    /// Ctrl+Alt+Shift+F12 rather than anything involving Esc: Ctrl+Shift+Esc is Task
    /// Manager, and a kill switch that opens a window on the way past is worse than
    /// useless.
    /// </summary>
    public static readonly ushort[] KillChord =
    {
        VirtualKeys.Control, VirtualKeys.Menu, VirtualKeys.Shift, VirtualKeys.F12
    };

    public const string KillChordDescription = "Ctrl+Alt+Shift+F12";

    /// <summary>
    /// Generous because of what actually drives this: a local vision model on a 4K
    /// screenshot takes one to two minutes per round trip, so a five-minute idle
    /// window expired mid-descent and revoked control from a model that was working
    /// normally. This measures abandonment, not thinking time.
    /// </summary>
    private static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan WatchdogInterval = TimeSpan.FromMilliseconds(100);

    private readonly DesktopCaptureService _capture;
    private readonly GridOverlayRenderer _renderer;
    private readonly DesktopInputService _input;
    private readonly object _gate = new();
    private readonly List<GridView> _zoomStack = new();

    /// <summary>
    /// Every region gridded this session, in order.
    ///
    /// Exists because pruning old screenshots also prunes the model's memory of where
    /// it has already looked. Without this it can fall into a perfect limit cycle —
    /// zoom here, find nothing, zoom out, zoom to the same place again — and it did,
    /// for eleven consecutive round trips, with identical reasoning each time.
    /// </summary>
    private readonly List<ScreenRect> _visited = new();

    private CancellationTokenSource? _watchdog;
    private bool _isActive;
    private bool _disposed;

    public ComputerUseSession(
        DesktopCaptureService capture,
        GridOverlayRenderer renderer,
        DesktopInputService input)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _input = input ?? throw new ArgumentNullException(nameof(input));
    }

    /// <summary>How long control survives with no tool call before it lapses.</summary>
    public TimeSpan IdleTimeout { get; set; } = DefaultIdleTimeout;

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _isActive;
            }
        }
    }

    /// <summary>Why control ended, for the message the model gets when it tries to act anyway.</summary>
    public string? EndedReason { get; private set; }

    public DateTimeOffset LastActivityUtc { get; private set; }

    public IReadOnlyList<MonitorInfo> Monitors { get; private set; } = Array.Empty<MonitorInfo>();

    /// <summary>The view the model is currently looking at, or null before the first grid.</summary>
    public GridView? CurrentView
    {
        get
        {
            lock (_gate)
            {
                return _zoomStack.Count > 0 ? _zoomStack[^1] : null;
            }
        }
    }

    /// <summary>
    /// True once something has been clicked or typed since the current view was
    /// rendered. The screen has probably changed, so the labels may no longer point
    /// at what they pointed at.
    /// </summary>
    public bool ViewIsStale { get; private set; }

    public int ZoomDepth
    {
        get
        {
            lock (_gate)
            {
                return _zoomStack.Count;
            }
        }
    }

    public ScreenRect DesktopBounds => _capture.GetVirtualDesktopBounds();

    /// <summary>
    /// Takes control of the desktop. The caller is responsible for having obtained the
    /// operator's permission first — this only records that it happened.
    /// </summary>
    public IReadOnlyList<MonitorInfo> Begin(string reason)
    {
        AutomatonDebug.Log($"ComputerUseSession.Begin: Entry - reason='{reason}'");

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("A reason for taking control is required.", nameof(reason));
        }

        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_gate)
        {
            _zoomStack.Clear();
            _isActive = true;
        }

        EndedReason = null;
        ViewIsStale = false;
        LastActivityUtc = DateTimeOffset.UtcNow;
        Monitors = _capture.GetMonitors();

        StartWatchdog();
        ComputerUseViewFeed.PublishSessionStarted(reason);

        AutomatonDebug.Log($"ComputerUseSession.Begin: Exit - control granted over {Monitors.Count} monitor(s), desktop={DesktopBounds}, kill chord={KillChordDescription}, idle timeout={IdleTimeout.TotalMinutes:0.#} min");
        return Monitors;
    }

    /// <summary>
    /// Releases control. Safe to call when control was never taken.
    /// </summary>
    public void End(string reason)
    {
        AutomatonDebug.Log($"ComputerUseSession.End: Entry - reason='{reason}', wasActive={IsActive}");

        lock (_gate)
        {
            _isActive = false;
            _zoomStack.Clear();
        }

        EndedReason = string.IsNullOrWhiteSpace(reason) ? "released" : reason;
        ViewIsStale = false;

        StopWatchdog();
        ComputerUseViewFeed.PublishSessionEnded(EndedReason);

        AutomatonDebug.Log($"ComputerUseSession.End: Exit - control released ({EndedReason})");
    }

    /// <summary>
    /// Captures a region, draws the labelled grid over it, and makes it the current
    /// view. Pushes onto the zoom stack unless it replaces the view at the same depth.
    /// </summary>
    public GridView Grid(ScreenRect region, int rows, int columns, bool pushZoom)
    {
        AutomatonDebug.Log($"ComputerUseSession.Grid: Entry - region={region}, rows={rows}, columns={columns}, pushZoom={pushZoom}");

        EnsureUsable();

        var clamped = region.ClampInside(DesktopBounds);
        if (clamped.IsEmpty)
        {
            throw new ArgumentException($"Region {region} does not intersect the desktop {DesktopBounds}.", nameof(region));
        }

        using var bitmap = _capture.CaptureRegion(clamped);
        var view = _renderer.Render(bitmap, clamped, rows, columns);

        lock (_gate)
        {
            if (!pushZoom && _zoomStack.Count > 0)
            {
                _zoomStack[^1] = view;
            }
            else
            {
                _zoomStack.Add(view);
            }
        }

        ViewIsStale = false;
        Touch();

        lock (_gate)
        {
            _visited.Add(clamped);
        }

        PublishView(view, pushZoom ? "grid" : "re-grid");

        AutomatonDebug.Log($"ComputerUseSession.Grid: Exit - region={clamped}, depth={ZoomDepth}, pitch={view.ScreenPitchX:0.#}x{view.ScreenPitchY:0.#}px, {view.Labels.Count} labels, visitedBefore={TimesVisited(clamped) - 1}");
        return view;
    }

    /// <summary>
    /// Re-renders the view one level up the zoom stack. Returns null when already at
    /// the top, which the caller reports rather than treating as an error.
    /// </summary>
    public GridView? ZoomOut()
    {
        AutomatonDebug.Log($"ComputerUseSession.ZoomOut: Entry - depth={ZoomDepth}");

        EnsureUsable();

        GridView? parent;

        lock (_gate)
        {
            if (_zoomStack.Count < 2)
            {
                AutomatonDebug.Log("ComputerUseSession.ZoomOut: Exit - already at the top of the zoom stack");
                return null;
            }

            _zoomStack.RemoveAt(_zoomStack.Count - 1);
            parent = _zoomStack[^1];
            _zoomStack.RemoveAt(_zoomStack.Count - 1);
        }

        // Re-capture rather than reuse the stored image: the screen has very likely
        // changed since that view was rendered, and handing back a stale picture is
        // how a model ends up clicking something that is no longer there.
        var refreshed = Grid(parent.Region, parent.Rows, parent.Columns, pushZoom: true);

        AutomatonDebug.Log($"ComputerUseSession.ZoomOut: Exit - region={refreshed.Region}, depth={ZoomDepth}");
        return refreshed;
    }

    /// <summary>
    /// Captures a region with no grid drawn on it, for when the chips are covering
    /// the thing the model is trying to identify.
    /// </summary>
    /// <param name="showPointer">
    /// Marks where the mouse pointer actually is. Off by default, and never set by
    /// the grid path: this exists to close the aim loop after <c>cu_move</c>, which
    /// resolves a label to a point exactly as <c>cu_click</c> does, so what the
    /// marker confirms is the real click target.
    /// </param>
    public (byte[] Bytes, string MediaType, ScreenRect Region) Screenshot(ScreenRect? region, bool showPointer = false)
    {
        AutomatonDebug.Log($"ComputerUseSession.Screenshot: Entry - region={region?.ToString() ?? "current"}, showPointer={showPointer}");

        EnsureUsable();

        var target = region ?? CurrentView?.Region ?? DesktopBounds;
        var clamped = target.ClampInside(DesktopBounds);

        using var bitmap = _capture.CaptureRegion(clamped);

        // Rendering a 1x1 grid gives the same crop, scaling and encoding path as a
        // normal view; the only difference is that the four labels sit on the corners
        // where they cover nothing interesting.
        ScreenPoint? pointer = null;
        if (showPointer)
        {
            pointer = _input.GetCursorPosition();
            AutomatonDebug.Log($"ComputerUseSession.Screenshot: pointer is at ({pointer.Value.X},{pointer.Value.Y})");
        }

        var view = _renderer.Render(bitmap, clamped, 1, 1, pointer: pointer);
        Touch();

        PublishView(view, "screenshot");

        AutomatonDebug.Log($"ComputerUseSession.Screenshot: Exit - region={clamped}, {view.ImageBytes.Length} bytes");
        return (view.ImageBytes, view.MediaType, clamped);
    }

    /// <summary>
    /// Turns a label from the current view into the screen point it marks.
    /// </summary>
    public GridLabel ResolveLabel(string? label)
    {
        EnsureUsable();

        var view = CurrentView;
        if (view is null)
        {
            throw new InvalidOperationException("There is no current view. Call cu_grid first so the labels exist.");
        }

        var resolved = view.Resolve(label);
        if (resolved is null)
        {
            var first = GridLabelNaming.Build(0, 0);
            var last = GridLabelNaming.Build(view.Rows, view.Columns);

            throw new ArgumentException(
                $"'{label}' is not a label in the current view. Labels run {first} to {last}: rows are letters A onwards, columns are numbers from 1.",
                nameof(label));
        }

        return resolved;
    }

    /// <summary>
    /// The region one cell across centred on a label — what a zoom step crops.
    /// </summary>
    public ScreenRect CellAround(GridLabel label)
    {
        ArgumentNullException.ThrowIfNull(label);

        var view = CurrentView ?? throw new InvalidOperationException("There is no current view to zoom into.");
        return view.CellAround(label, DesktopBounds);
    }

    public void Click(GridLabel label, MouseButton button, int count)
    {
        ArgumentNullException.ThrowIfNull(label);

        AutomatonDebug.Log($"ComputerUseSession.Click: Entry - label={label.Label}, point={label.Point}, button={button}, count={count}");

        EnsureUsable();
        _input.Click(label.Point, button, count);
        MarkScreenChanged();

        AutomatonDebug.Log($"ComputerUseSession.Click: Exit - clicked {label.Label} at {label.Point}");
    }

    public void Drag(GridLabel from, GridLabel to, MouseButton button)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);

        AutomatonDebug.Log($"ComputerUseSession.Drag: Entry - {from.Label}{from.Point} -> {to.Label}{to.Point}, button={button}");

        EnsureUsable();
        _input.Drag(from.Point, to.Point, button);
        MarkScreenChanged();

        AutomatonDebug.Log($"ComputerUseSession.Drag: Exit - dragged {from.Label} to {to.Label}");
    }

    public void MoveTo(GridLabel label)
    {
        ArgumentNullException.ThrowIfNull(label);

        AutomatonDebug.Log($"ComputerUseSession.MoveTo: Entry - label={label.Label}, point={label.Point}");

        EnsureUsable();
        _input.MoveTo(label.Point);
        Touch();

        // A hover changes what is on screen (tooltips, menus, highlights) even though
        // nothing was pressed, so the current view is no longer what the model saw.
        ViewIsStale = true;

        AutomatonDebug.Log($"ComputerUseSession.MoveTo: Exit - pointer at {label.Point}");
    }

    public void Scroll(GridLabel label, int notches, bool horizontal)
    {
        ArgumentNullException.ThrowIfNull(label);

        AutomatonDebug.Log($"ComputerUseSession.Scroll: Entry - label={label.Label}, notches={notches}, horizontal={horizontal}");

        EnsureUsable();
        _input.Scroll(label.Point, notches, horizontal);
        MarkScreenChanged();

        AutomatonDebug.Log($"ComputerUseSession.Scroll: Exit - scrolled at {label.Point}");
    }

    public void TypeText(string text)
    {
        AutomatonDebug.Log($"ComputerUseSession.TypeText: Entry - {text?.Length ?? 0} character(s)");

        EnsureUsable();
        _input.TypeText(text ?? string.Empty);
        MarkScreenChanged();

        AutomatonDebug.Log($"ComputerUseSession.TypeText: Exit");
    }

    public void PressKeys(string keys)
    {
        AutomatonDebug.Log($"ComputerUseSession.PressKeys: Entry - keys='{keys}'");

        EnsureUsable();
        _input.PressKeys(keys);
        MarkScreenChanged();

        AutomatonDebug.Log($"ComputerUseSession.PressKeys: Exit - pressed '{keys}'");
    }

    /// <summary>
    /// How many times this exact region has been gridded, this one included.
    /// </summary>
    public int TimesVisited(ScreenRect region)
    {
        lock (_gate)
        {
            return _visited.Count(r =>
                r.X == region.X && r.Y == region.Y &&
                r.Width == region.Width && r.Height == region.Height);
        }
    }

    /// <summary>
    /// The distinct regions gridded so far, oldest first, excluding whole-desktop
    /// views — those are re-orientation, not places the model has searched.
    /// </summary>
    public IReadOnlyList<ScreenRect> DistinctVisitedRegions()
    {
        var desktop = DesktopBounds;
        var seen = new List<ScreenRect>();

        lock (_gate)
        {
            foreach (var region in _visited)
            {
                if (region.Width >= desktop.Width && region.Height >= desktop.Height)
                {
                    continue;
                }

                if (seen.Any(r => r.X == region.X && r.Y == region.Y && r.Width == region.Width && r.Height == region.Height))
                {
                    continue;
                }

                seen.Add(region);
            }
        }

        return seen;
    }

    /// <summary>
    /// Parses the region forms the model may name: a named third of the desktop, the
    /// whole desktop, one monitor, or the rect between two labels of the current view.
    /// </summary>
    public ScreenRect ParseRegion(string? region)
    {
        AutomatonDebug.Log($"ComputerUseSession.ParseRegion: Entry - region='{region ?? "null"}'");

        if (string.IsNullOrWhiteSpace(region) || region.Equals("screen", StringComparison.OrdinalIgnoreCase) || region.Equals("desktop", StringComparison.OrdinalIgnoreCase))
        {
            AutomatonDebug.Log($"ComputerUseSession.ParseRegion: Exit - whole desktop {DesktopBounds}");
            return DesktopBounds;
        }

        var trimmed = region.Trim();

        if (TryParseNamedThird(trimmed, out var named))
        {
            AutomatonDebug.Log($"ComputerUseSession.ParseRegion: Exit - named region '{trimmed}' = {named}");
            return named;
        }

        if (trimmed.StartsWith("monitor:", StringComparison.OrdinalIgnoreCase))
        {
            var indexText = trimmed["monitor:".Length..];

            if (!int.TryParse(indexText, out var index))
            {
                throw new ArgumentException($"Could not read a monitor number from '{region}'. Use monitor:1, monitor:2 and so on.", nameof(region));
            }

            var monitor = Monitors.FirstOrDefault(m => m.Index == index);
            if (monitor is null)
            {
                throw new ArgumentException($"There is no monitor {index}. Available: {string.Join(", ", Monitors.Select(m => m.Index))}.", nameof(region));
            }

            AutomatonDebug.Log($"ComputerUseSession.ParseRegion: Exit - monitor {index} {monitor.Bounds}");
            return monitor.Bounds;
        }

        if (trimmed.Contains(':', StringComparison.Ordinal))
        {
            var parts = trimmed.Split(':', 2);
            var topLeft = ResolveLabel(parts[0]);
            var bottomRight = ResolveLabel(parts[1]);

            var x = Math.Min(topLeft.Point.X, bottomRight.Point.X);
            var y = Math.Min(topLeft.Point.Y, bottomRight.Point.Y);
            var width = Math.Abs(bottomRight.Point.X - topLeft.Point.X);
            var height = Math.Abs(bottomRight.Point.Y - topLeft.Point.Y);

            if (width < 8 || height < 8)
            {
                throw new ArgumentException($"The region between {parts[0]} and {parts[1]} is only {width}x{height} pixels. Pick labels further apart.", nameof(region));
            }

            AutomatonDebug.Log($"ComputerUseSession.ParseRegion: Exit - label rect {width}x{height}+{x}+{y}");
            return new ScreenRect(x, y, width, height);
        }

        throw new ArgumentException(
            $"Could not read region '{region}'. Use a named area ({string.Join(", ", NamedRegions)}), 'screen', 'monitor:N', or two labels from the current view like 'B2:C4'.",
            nameof(region));
    }

    /// <summary>The named areas <see cref="ParseRegion"/> understands.</summary>
    public static readonly string[] NamedRegions =
    {
        "top-left", "top", "top-right",
        "left", "centre", "right",
        "bottom-left", "bottom", "bottom-right",
        "top-strip", "bottom-strip", "left-strip", "right-strip"
    };

    /// <summary>
    /// Named areas of the desktop: the nine thirds, plus four edge strips.
    ///
    /// These exist because of a specific failure. The model could see roughly where
    /// its target was — "to the right of the weather widget" — but the only way to
    /// look closer was <c>around</c>, which drops it into a single cell. It stepped
    /// one cell right, found nothing, and gave up rather than continuing along the
    /// taskbar, because a cell at that depth is 120px and the target was 500px away.
    ///
    /// A named area lets it say "show me the bottom strip" and get the whole taskbar
    /// at a readable scale in one call, instead of walking it 120px at a time.
    /// </summary>
    private bool TryParseNamedThird(string name, out ScreenRect region)
    {
        region = default;

        var desktop = DesktopBounds;
        var thirdWidth = Math.Max(1, desktop.Width / 3);
        var thirdHeight = Math.Max(1, desktop.Height / 3);

        // A strip is a fifth of the screen deep rather than a third: a taskbar or a
        // title bar is a thin band, and including a third of the screen with it
        // shrinks the band back down to where it cannot be read.
        var stripHeight = Math.Max(1, desktop.Height / 5);
        var stripWidth = Math.Max(1, desktop.Width / 5);

        var left = desktop.X;
        var middleX = desktop.X + thirdWidth;
        var rightX = desktop.X + (2 * thirdWidth);

        var top = desktop.Y;
        var middleY = desktop.Y + thirdHeight;
        var bottomY = desktop.Y + (2 * thirdHeight);

        region = name.ToLowerInvariant() switch
        {
            "top-left" => new ScreenRect(left, top, thirdWidth, thirdHeight),
            "top" => new ScreenRect(middleX, top, thirdWidth, thirdHeight),
            "top-right" => new ScreenRect(rightX, top, thirdWidth, thirdHeight),
            "left" => new ScreenRect(left, middleY, thirdWidth, thirdHeight),
            "centre" or "center" or "middle" => new ScreenRect(middleX, middleY, thirdWidth, thirdHeight),
            "right" => new ScreenRect(rightX, middleY, thirdWidth, thirdHeight),
            "bottom-left" => new ScreenRect(left, bottomY, thirdWidth, thirdHeight),
            "bottom" => new ScreenRect(middleX, bottomY, thirdWidth, thirdHeight),
            "bottom-right" => new ScreenRect(rightX, bottomY, thirdWidth, thirdHeight),
            "top-strip" => new ScreenRect(desktop.X, desktop.Y, desktop.Width, stripHeight),
            "bottom-strip" => new ScreenRect(desktop.X, desktop.Bottom - stripHeight, desktop.Width, stripHeight),
            "left-strip" => new ScreenRect(desktop.X, desktop.Y, stripWidth, desktop.Height),
            "right-strip" => new ScreenRect(desktop.Right - stripWidth, desktop.Y, stripWidth, desktop.Height),
            _ => default
        };

        return !region.IsEmpty;
    }

    /// <summary>
    /// Records that something was clicked or typed, so the next action is told the
    /// view is stale before it resolves a label against it.
    /// </summary>
    public void MarkScreenChanged()
    {
        ViewIsStale = true;
        Touch();
    }

    /// <summary>
    /// Throws with an explanation whenever control is not usable — never taken, ended,
    /// revoked by the kill chord, or lapsed through inactivity.
    /// </summary>
    public void EnsureUsable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!IsActive)
        {
            var suffix = string.IsNullOrEmpty(EndedReason) ? string.Empty : $" ({EndedReason})";
            throw new InvalidOperationException($"Computer use is not active{suffix}. Call cu_begin first.");
        }

        var idle = DateTimeOffset.UtcNow - LastActivityUtc;
        if (idle <= IdleTimeout)
        {
            return;
        }

        End($"lapsed after {idle.TotalMinutes:0.#} minutes of inactivity");
        throw new InvalidOperationException(
            $"Computer use lapsed after {idle.TotalMinutes:0.#} minutes without a tool call. Call cu_begin again if the task is still running.");
    }

    private void Touch()
    {
        LastActivityUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Hands a rendered view to anything watching the descent.
    ///
    /// Fire-and-forget by design: the descent must not slow down, fail, or behave
    /// differently because a window is or is not open.
    /// </summary>
    private void PublishView(GridView view, string kind)
    {
        if (view is null)
        {
            return;
        }

        ComputerUseViewFeed.PublishView(new ComputerUseViewEventArgs
        {
            Kind = kind,
            ImageBytes = view.ImageBytes,
            MediaType = view.MediaType,
            Region = view.Region,
            Rows = view.Rows,
            Columns = view.Columns,
            Magnification = view.Magnification,
            ScreenPitchX = view.ScreenPitchX,
            ScreenPitchY = view.ScreenPitchY,
            ZoomDepth = ZoomDepth,
            Where = GridOverlayRenderer.DescribePosition(view.Region, DesktopBounds)
        });
    }

    private void StartWatchdog()
    {
        StopWatchdog();

        var cts = new CancellationTokenSource();
        _watchdog = cts;

        _ = Task.Run(async () =>
        {
            AutomatonDebug.Log($"ComputerUseSession.Watchdog: Entry - polling for {KillChordDescription} every {WatchdogInterval.TotalMilliseconds:0}ms");

            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    if (DesktopInputService.IsChordDown(KillChord))
                    {
                        AutomatonDebug.LogWarning($"ComputerUseSession.Watchdog: {KillChordDescription} pressed, revoking desktop control");
                        End($"revoked by the operator with {KillChordDescription}");
                        return;
                    }

                    await Task.Delay(WatchdogInterval, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown when control is released.
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"ComputerUseSession.Watchdog: Failed, the kill chord is no longer being watched: {ex.GetType().Name}: {ex.Message}");
            }

            AutomatonDebug.Log("ComputerUseSession.Watchdog: Exit");
        }, cts.Token);
    }

    private void StopWatchdog()
    {
        var watchdog = Interlocked.Exchange(ref _watchdog, null);
        if (watchdog is null)
        {
            return;
        }

        watchdog.Cancel();
        watchdog.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopWatchdog();

        lock (_gate)
        {
            _isActive = false;
            _zoomStack.Clear();
        }
    }
}
