using System.Collections.ObjectModel;
using Avalonia.Threading;
using Automaton.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

public sealed class NetQueueWindowViewModel : ObservableObject, IDisposable
{
    private readonly MainWindowViewModel _mainWindowViewModel;
    private readonly DispatcherTimer _refreshTimer;

    private string _statusText = "Queue (0)";
    private string _lastUpdatedText = "Not updated yet";

    public NetQueueWindowViewModel(MainWindowViewModel mainWindowViewModel)
    {
        _mainWindowViewModel = mainWindowViewModel;
        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _refreshTimer.Tick += OnRefreshTimerTick;
        Refresh();
        _refreshTimer.Start();
    }

    public ObservableCollection<RemoteSessionQueueSnapshotItem> Items { get; } = [];

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string LastUpdatedText
    {
        get => _lastUpdatedText;
        private set => SetProperty(ref _lastUpdatedText, value);
    }

    private void OnRefreshTimerTick(object? sender, EventArgs e)
    {
        Refresh();
    }

    public void Refresh()
    {
        var snapshot = _mainWindowViewModel.GetNetworkQueueSnapshot();
        Items.Clear();
        foreach (var item in snapshot)
        {
            Items.Add(item);
        }

        StatusText = $"Queue ({snapshot.Count})";
        LastUpdatedText = $"Updated {DateTime.Now:HH:mm:ss}";
    }

    public void Dispose()
    {
        _refreshTimer.Stop();
        _refreshTimer.Tick -= OnRefreshTimerTick;
    }
}
