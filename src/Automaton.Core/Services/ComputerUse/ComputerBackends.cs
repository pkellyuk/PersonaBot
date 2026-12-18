using SkiaSharp;

namespace Automaton.Core.Services.ComputerUse;

/// <summary>Optional quarter-size, whole-screen BGRA frame. Caller owns the bitmap.</summary>
public interface IComputerPreview
{
    int ThumbnailWidth => 320;
    SKBitmap? TryCapturePreview();
}

/// <summary>
/// The screen computer use looks at: the Windows desktop (<see cref="DesktopCaptureService"/>) or the
/// model's own VPS (<see cref="VirtualBox.VirtualBoxScreen"/>, XVPS.md). Everything above this - grid
/// descent, labels, change detection, text finding - works on whichever it is given.
/// </summary>
public interface IComputerScreen
{
    /// <summary>The whole screen area, in the coordinates input is given in.</summary>
    ScreenRect GetVirtualDesktopBounds();

    IReadOnlyList<MonitorInfo> GetMonitors();

    /// <summary>A picture of part of the screen, in <see cref="SKColorType.Bgra8888"/>. The caller disposes it.</summary>
    SKBitmap CaptureRegion(ScreenRect region);

    /// <summary>A picture of the whole screen, in <see cref="SKColorType.Bgra8888"/>. The caller disposes it.</summary>
    SKBitmap CaptureVirtualDesktop();
}

/// <summary>The mouse and keyboard computer use drives, on the same machine as its <see cref="IComputerScreen"/>.</summary>
public interface IComputerInput
{
    void MoveTo(ScreenPoint point);

    void Click(ScreenPoint point, MouseButton button = MouseButton.Left, int count = 1);

    void Drag(ScreenPoint from, ScreenPoint to, MouseButton button = MouseButton.Left, PointerPath? path = null, TimeSpan? duration = null);

    /// <summary>Scrolls the wheel at a point. Positive notches scroll up or left.</summary>
    void Scroll(ScreenPoint point, int notches, bool horizontal = false);

    void TypeText(string text, Func<bool>? shouldStop = null);

    /// <summary>A key combination such as "ctrl+l", "alt+f4", "enter".</summary>
    void PressKeys(string keys);

    /// <summary>Where the pointer is, as far as this side knows.</summary>
    ScreenPoint GetCursorPosition();
}

/// <summary>
/// The windows on the machine computer use is driving - listed, found by point, brought to the front.
/// Only the Windows desktop has these (<see cref="DesktopWindowService"/>); the VPS's windows live inside
/// its guest, out of the host's reach, so it gets <see cref="NoComputerWindows"/>.
/// </summary>
public interface IComputerWindows
{
    WindowSnapshot Capture();

    (IntPtr Handle, uint ProcessId) TopLevelWindowAt(ScreenPoint point);

    bool BringToFront(IntPtr handle);
}

/// <summary>A machine whose windows cannot be seen from here: no windows, nothing to focus.</summary>
public sealed class NoComputerWindows : IComputerWindows
{
    public static readonly NoComputerWindows Instance = new();

    public WindowSnapshot Capture() => new();

    public (IntPtr Handle, uint ProcessId) TopLevelWindowAt(ScreenPoint point) => (IntPtr.Zero, 0);

    public bool BringToFront(IntPtr handle) => false;
}

/// <summary>An open connection to the VPS: its screen and input, released when disposed.</summary>
public sealed class VpsConnection : IDisposable
{
    private readonly IDisposable? _owner;

    public VpsConnection(string name, IComputerScreen screen, IComputerInput input, IDisposable? owner)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Screen = screen ?? throw new ArgumentNullException(nameof(screen));
        Input = input ?? throw new ArgumentNullException(nameof(input));
        _owner = owner;
    }

    public string Name { get; }

    public IComputerScreen Screen { get; }

    public IComputerInput Input { get; }

    public void Dispose() => _owner?.Dispose();
}

/// <summary>Opens the VPS for computer use, starting it first when it is off (XVPS.md §4.2).</summary>
public interface IVpsConnector
{
    /// <summary>The machine's name, for messages.</summary>
    string Name { get; }

    VpsConnection Connect(CancellationToken cancellationToken = default);
}
