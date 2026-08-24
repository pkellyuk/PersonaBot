namespace Automaton.Core.Services.ComputerUse;

/// <summary>
/// Broadcasts every view the model is shown, so a UI can display the descent as it
/// happens.
///
/// Separate from the chat transcript on purpose. The transcript shows what the
/// conversation contained; this shows what the model actually looked at, in order,
/// including views that pruning has since removed from the conversation entirely. It
/// is also the only place a whole descent can be reviewed step by step after the
/// fact, without scrolling back through a chat.
///
/// Static, matching <c>SystemEvents</c>: subscribers are windows that come and go,
/// and threading a notification bus through the DI graph to reach them buys nothing.
/// Deliberately free of any platform annotation so UI projects can subscribe without
/// taking a dependency on the Windows-only capture stack.
/// </summary>
public static class ComputerUseViewFeed
{
    private static int _sequence;

    /// <summary>
    /// Raised on the thread that rendered the view — a background tool-execution
    /// thread, never the UI thread. Subscribers must marshal before touching UI.
    /// </summary>
    public static event EventHandler<ComputerUseViewEventArgs>? ViewPublished;

    /// <summary>Raised when a session takes control, so a viewer can reset and open.</summary>
    public static event EventHandler<ComputerUseSessionEventArgs>? SessionStarted;

    /// <summary>Raised when control is released, whatever the reason.</summary>
    public static event EventHandler<ComputerUseSessionEventArgs>? SessionEnded;

    public static void PublishView(ComputerUseViewEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);

        args.Sequence = Interlocked.Increment(ref _sequence);

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ComputerUseViewFeed] PublishView: step {args.Sequence}, kind={args.Kind}, region={args.Region}, {args.ImageBytes.Length} bytes");

        try
        {
            ViewPublished?.Invoke(null, args);
        }
        catch (Exception ex)
        {
            // A broken viewer must never take the descent down with it.
            AutomatonDebug.LogError($"[ComputerUseViewFeed] PublishView: a subscriber threw, ignoring: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public static void PublishSessionStarted(string reason)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ComputerUseViewFeed] PublishSessionStarted: reason='{reason}'");

        try
        {
            SessionStarted?.Invoke(null, new ComputerUseSessionEventArgs { Reason = reason ?? string.Empty });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ComputerUseViewFeed] PublishSessionStarted: a subscriber threw, ignoring: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public static void PublishSessionEnded(string reason)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ComputerUseViewFeed] PublishSessionEnded: reason='{reason}'");

        try
        {
            SessionEnded?.Invoke(null, new ComputerUseSessionEventArgs { Reason = reason ?? string.Empty });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ComputerUseViewFeed] PublishSessionEnded: a subscriber threw, ignoring: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>
/// One view the model was shown.
/// </summary>
public sealed class ComputerUseViewEventArgs : EventArgs
{
    /// <summary>1-based position in the whole run, for ordering and display.</summary>
    public int Sequence { get; set; }

    /// <summary>"grid", "zoom out" or "screenshot".</summary>
    public string Kind { get; set; } = "grid";

    /// <summary>Encoded image exactly as the model received it.</summary>
    public byte[] ImageBytes { get; set; } = Array.Empty<byte>();

    public string MediaType { get; set; } = "image/jpeg";

    public ScreenRect Region { get; set; }

    public int Rows { get; set; }

    public int Columns { get; set; }

    public double Magnification { get; set; }

    public double ScreenPitchX { get; set; }

    public double ScreenPitchY { get; set; }

    /// <summary>Zoom depth at the time, so the descent's shape is visible in the list.</summary>
    public int ZoomDepth { get; set; }

    /// <summary>Plain-language position on the desktop, e.g. "the bottom-left of the desktop".</summary>
    public string Where { get; set; } = string.Empty;

    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A desktop-control session starting or ending.
/// </summary>
public sealed class ComputerUseSessionEventArgs : EventArgs
{
    public string Reason { get; set; } = string.Empty;

    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
}
