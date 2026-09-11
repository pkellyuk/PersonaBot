using System;
using System.Linq;
using Automaton.Core.Services;
using Automaton.Core.Services.ComputerUse;
using Automaton.UI.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Automaton.UI.Views;

/// <summary>
/// Shows every view the model is given, in order, while it drives the desktop.
///
/// A window rather than chat-only rendering for two reasons: the chat scrolls away
/// under a long descent, and image pruning removes older views from the conversation
/// entirely — so after the fact the transcript cannot show what the model actually
/// looked at. This can.
/// </summary>
public partial class ComputerUseViewerWindow : Window
{
    private static ComputerUseViewerWindow? _open;

    public ComputerUseViewerWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (ReferenceEquals(_open, this))
        {
            _open = null;
        }

        if (DataContext is IDisposable disposable)
        {
            disposable.Dispose();
        }

        base.OnClosed(e);
    }

    /// <summary>
    /// Brings the viewer up, reusing the existing one if it is already open.
    ///
    /// Never activates it. This opens at the moment the model takes control, and an
    /// activated window takes keyboard focus: the model's Esc and Enter went to the
    /// viewer instead of the app it was driving, and its clicks landed on the viewer
    /// because it had opened centred over that app. So it opens without focus, out of
    /// the way, and an already-open viewer is left exactly where the operator put it.
    ///
    /// Always unowned. An owned window cannot minimise to the taskbar — it collapses to
    /// a title-bar stub on the desktop — and the shortcut minimises it. Unowned windows
    /// do not close with the main window by themselves, so <see cref="CloseIfOpen"/> is
    /// wired to the main window's close instead.
    /// </summary>
    /// <param name="owner">Used only to find the screens.</param>
    /// <param name="startMinimisedOnSingleScreen">
    /// True when opening because a session started. False when the operator asked for
    /// it with the shortcut — then it should appear, whatever the screen layout.
    /// </param>
    public static ComputerUseViewerWindow Open(Window? owner, bool startMinimisedOnSingleScreen = true)
    {
        AutomatonDebug.Log($"ComputerUseViewerWindow.Open: Entry - alreadyOpen={_open != null}, startMinimisedOnSingleScreen={startMinimisedOnSingleScreen}");

        if (_open != null)
        {
            AutomatonDebug.Log("ComputerUseViewerWindow.Open: Exit - already open, left in place without activating");
            return _open;
        }

        var window = new ComputerUseViewerWindow
        {
            DataContext = new ComputerUseViewerViewModel()
        };

        _open = window;
        var onItsOwnScreen = window.PlaceOutOfTheWay(owner?.Screens ?? window.Screens);

        // One monitor: there is nowhere the viewer cannot cover the app being driven.
        // Even tucked into a corner it sat over a Steam window that filled most of a 4K
        // screen, so a session-start open puts it on the taskbar and the operator brings
        // it up with the shortcut when they want it.
        var minimised = !onItsOwnScreen && startMinimisedOnSingleScreen;
        if (minimised)
        {
            window.WindowState = WindowState.Minimized;
        }

        window.Show();

        AutomatonDebug.Log($"ComputerUseViewerWindow.Open: Exit - opened a new viewer window {(onItsOwnScreen ? "on a secondary screen" : minimised ? "minimised, single screen" : "bottom-right, single screen")}");
        return window;
    }

    /// <summary>
    /// What the shortcut does: shows the viewer if it is not already in view, hides it
    /// if it is.
    ///
    /// "In view" means actually visible on top at its centre, not merely not minimised —
    /// a viewer buried behind the app being driven should come up on the first press,
    /// not be minimised by it. Neither direction takes focus: the operator may press this
    /// while the model is typing into another app.
    /// </summary>
    public static void Toggle(Func<Window?> ownerResolver)
    {
        ArgumentNullException.ThrowIfNull(ownerResolver);

        if (_open is null)
        {
            var opened = Open(ownerResolver(), startMinimisedOnSingleScreen: false);
            RaiseWithoutFocus(opened);
            AutomatonDebug.Log("ComputerUseViewerWindow.Toggle: opened and raised");
            return;
        }

        var handle = _open.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        if (!_open.IsVisible || IsIconic(handle) || !IsOnTopAtCentre(handle))
        {
            if (!_open.IsVisible)
            {
                _open.Show();
            }

            RaiseWithoutFocus(_open);
            AutomatonDebug.Log("ComputerUseViewerWindow.Toggle: raised");
        }
        else
        {
            ShowWindow(handle, SW_SHOWMINNOACTIVE);
            AutomatonDebug.Log("ComputerUseViewerWindow.Toggle: minimised");
        }
    }

    /// <summary>Closes the viewer if there is one. Wired to the main window closing.</summary>
    public static void CloseIfOpen()
    {
        _open?.Close();
    }

    /// <summary>
    /// Restores the window if minimised and puts it on top of the other windows, without
    /// activating it. The topmost-then-not flip is what reliably lifts a window above the
    /// foreground app from a process that is not in the foreground.
    /// </summary>
    private static void RaiseWithoutFocus(Window window)
    {
        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        if (IsIconic(handle))
        {
            ShowWindow(handle, SW_SHOWNOACTIVATE);
        }

        const uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW;
        SetWindowPos(handle, HWND_TOPMOST, 0, 0, 0, 0, flags);
        SetWindowPos(handle, HWND_NOTOPMOST, 0, 0, 0, 0, flags);
    }

    private static bool IsOnTopAtCentre(IntPtr handle)
    {
        if (!GetWindowRect(handle, out var rect))
        {
            return false;
        }

        var centre = new POINT { X = (rect.Left + rect.Right) / 2, Y = (rect.Top + rect.Bottom) / 2 };
        var there = WindowFromPoint(centre);
        return there != IntPtr.Zero && GetAncestor(there, GA_ROOT) == handle;
    }

    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_SHOWMINNOACTIVE = 7;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint GA_ROOT = 2;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr handle, out RECT rect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr handle, uint flags);

    /// <summary>
    /// Puts the viewer where the model is least likely to need to click.
    ///
    /// On a second monitor when there is one — the model works on the primary display
    /// by default, and the operator gets the whole view. On a single monitor, a smaller
    /// window in the bottom-right corner of the work area, which is where it restores to
    /// from the taskbar.
    /// </summary>
    /// <returns>True when the viewer has a screen to itself.</returns>
    private bool PlaceOutOfTheWay(Screens? screens)
    {
        var all = screens?.All;
        if (all is null || all.Count == 0)
        {
            AutomatonDebug.Log("ComputerUseViewerWindow.PlaceOutOfTheWay: no screen information, leaving the default position");
            return false;
        }

        var primary = screens!.Primary ?? all[0];
        var secondary = all
            .Where(s => !s.IsPrimary)
            .OrderByDescending(s => (long)s.WorkingArea.Width * s.WorkingArea.Height)
            .FirstOrDefault();

        var screen = secondary ?? primary;
        var area = screen.WorkingArea;
        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;

        // Width and Height are device-independent; the work area is in physical pixels.
        var areaWidth = area.Width / scaling;
        var areaHeight = area.Height / scaling;

        if (secondary is null)
        {
            Width = Math.Clamp(areaWidth * 0.45, MinWidth, Width);
            Height = Math.Clamp(areaHeight * 0.55, MinHeight, Height);
        }

        Width = Math.Min(Width, areaWidth);
        Height = Math.Min(Height, areaHeight);

        var pixelWidth = (int)Math.Round(Width * scaling);
        var pixelHeight = (int)Math.Round(Height * scaling);
        var margin = (int)Math.Round(16 * scaling);

        var position = secondary is null
            ? new PixelPoint(area.Right - pixelWidth - margin, area.Bottom - pixelHeight - margin)
            : new PixelPoint(area.X + (area.Width - pixelWidth) / 2, area.Y + (area.Height - pixelHeight) / 2);

        Position = new PixelPoint(Math.Max(area.X, position.X), Math.Max(area.Y, position.Y));

        AutomatonDebug.Log($"ComputerUseViewerWindow.PlaceOutOfTheWay: Exit - {(secondary is null ? "bottom-right of the only screen" : "centred on a secondary screen")}, {Width:0}x{Height:0} DIP at {Position}");
        return secondary is not null;
    }

    /// <summary>
    /// Opens the viewer automatically the first time a session takes control, so the
    /// operator can see what is about to happen on their machine without having gone
    /// looking for a menu item first.
    ///
    /// Subscribed once for the process lifetime. The handler does nothing when a
    /// viewer is already open.
    /// </summary>
    public static void AutoOpenOnSessionStart(Func<Window?> ownerResolver)
    {
        ArgumentNullException.ThrowIfNull(ownerResolver);

        AutomatonDebug.Log("ComputerUseViewerWindow.AutoOpenOnSessionStart: Entry");

        ComputerUseViewFeed.SessionStarted += (_, args) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    AutomatonDebug.Log($"ComputerUseViewerWindow: Session started ({args.Reason}), opening the viewer");
                    Open(ownerResolver());
                }
                catch (Exception ex)
                {
                    // Never let a viewer failure stop the model from working.
                    AutomatonDebug.LogError($"ComputerUseViewerWindow: Failed to auto-open: {ex.GetType().Name}: {ex.Message}");
                }
            });
        };

        AutomatonDebug.Log("ComputerUseViewerWindow.AutoOpenOnSessionStart: Exit - subscribed");
    }
}
