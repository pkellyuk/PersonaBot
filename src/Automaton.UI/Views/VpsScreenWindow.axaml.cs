using System;
using Automaton.Core.Services;
using Automaton.UI.ViewModels;
using Avalonia.Controls;

namespace Automaton.UI.Views;

/// <summary>
/// The Computer pane's VPS screen in a window of its own, as large as Operator likes (XVPS.md §4.5).
/// One at a time; closing it - by Pop back in or the window's own close - puts the screen back
/// in the pane.
/// </summary>
public partial class VpsScreenWindow : Window
{
    private static VpsScreenWindow? _instance;

    public VpsScreenWindow()
    {
        InitializeComponent();
    }

    /// <summary>Opens the window on this view model, or brings the open one to the front.</summary>
    public static void ShowFor(MainWindowViewModel viewModel)
    {
        AutomatonDebug.Log("[VpsScreenWindow] ShowFor: Entry");
        if (viewModel == null)
        {
            throw new ArgumentNullException(nameof(viewModel));
        }

        if (_instance != null)
        {
            _instance.Activate();
            AutomatonDebug.Log("[VpsScreenWindow] ShowFor: Exit - already open, brought to the front");
            return;
        }

        var window = new VpsScreenWindow { DataContext = viewModel };
        window.Closed += (_, _) =>
        {
            _instance = null;
            AutomatonDebug.Log("[VpsScreenWindow] Closed: popping the screen back into the pane");
            viewModel.OnVpsScreenWindowClosed();
        };
        _instance = window;
        window.Show();
        AutomatonDebug.Log("[VpsScreenWindow] ShowFor: Exit - opened");
    }

    /// <summary>Closes the window if it is open. Its Closed handler pops the screen back in.</summary>
    public static void CloseIfOpen()
    {
        var window = _instance;
        if (window == null)
        {
            return;
        }

        AutomatonDebug.Log("[VpsScreenWindow] CloseIfOpen: closing");
        window.Close();
    }
}
