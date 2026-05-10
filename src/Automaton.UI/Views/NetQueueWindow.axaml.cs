using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Automaton.Core.Models;
using Automaton.UI.ViewModels;

namespace Automaton.UI.Views;

public partial class NetQueueWindow : Window
{
    public NetQueueWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is IDisposable disposable)
        {
            disposable.Dispose();
        }

        base.OnClosed(e);
    }

    public static NetQueueWindow Create(MainWindowViewModel mainWindowViewModel)
    {
        return new NetQueueWindow
        {
            DataContext = new NetQueueWindowViewModel(mainWindowViewModel)
        };
    }

    private void OnItemDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Interactive interactive)
        {
            return;
        }

        RemoteSessionQueueSnapshotItem? item = null;
        while (interactive != null)
        {
            if (interactive.DataContext is RemoteSessionQueueSnapshotItem snapshotItem)
            {
                item = snapshotItem;
                break;
            }
            interactive = interactive?.Parent as Interactive;
        }

        if (item == null)
        {
            return;
        }

        var detailVm = NetQueueDetailViewModel.FromSnapshotItem(item);
        var detailWindow = new NetQueueDetailWindow
        {
            DataContext = detailVm
        };

        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner != null)
        {
            detailWindow.Show(owner);
            return;
        }

        detailWindow.Show();
    }
}
