using System.Drawing;

namespace Automaton.Core.Services.ComputerUse;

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

    /// <summary>A picture of part of the screen. The caller disposes it.</summary>
    Bitmap CaptureRegion(ScreenRect region);

    /// <summary>A picture of the whole screen. The caller disposes it.</summary>
    Bitmap CaptureVirtualDesktop();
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
