using System;
using Automaton.Core.Services;
using Automaton.Core.Services.ComputerUse;
using Automaton.UI.ViewModels;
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
    /// </summary>
    public static ComputerUseViewerWindow Open(Window? owner)
    {
        AutomatonDebug.Log($"ComputerUseViewerWindow.Open: Entry - alreadyOpen={_open != null}");

        if (_open != null)
        {
            _open.Activate();
            AutomatonDebug.Log("ComputerUseViewerWindow.Open: Exit - reactivated the existing window");
            return _open;
        }

        var window = new ComputerUseViewerWindow
        {
            DataContext = new ComputerUseViewerViewModel()
        };

        _open = window;

        if (owner != null)
        {
            window.Show(owner);
        }
        else
        {
            window.Show();
        }

        AutomatonDebug.Log("ComputerUseViewerWindow.Open: Exit - opened a new viewer window");
        return window;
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
