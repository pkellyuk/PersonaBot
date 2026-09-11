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
    /// </summary>
    public static ComputerUseViewerWindow Open(Window? owner)
    {
        AutomatonDebug.Log($"ComputerUseViewerWindow.Open: Entry - alreadyOpen={_open != null}");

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

        if (onItsOwnScreen)
        {
            if (owner != null)
            {
                window.Show(owner);
            }
            else
            {
                window.Show();
            }
        }
        else
        {
            // One monitor: there is nowhere the viewer cannot cover the app being driven.
            // Even tucked into a corner it sat over a Steam window that filled most of a
            // 4K screen, so it starts minimised to the taskbar and the operator opens it
            // when they want it. Unowned, because an owned window cannot minimise to the
            // taskbar — it collapses to a title bar stub on the desktop instead.
            window.WindowState = WindowState.Minimized;
            window.Show();
        }

        AutomatonDebug.Log($"ComputerUseViewerWindow.Open: Exit - opened a new viewer window {(onItsOwnScreen ? "on a secondary screen" : "minimised, single screen")}");
        return window;
    }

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
