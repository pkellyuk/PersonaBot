using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows.Input;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// View model for the Inbox — a single place collecting AI-posted alerts from any
/// conversation. Subscribes to <see cref="SystemEvents.OnInboxItemAdded"/> so new alerts
/// appear live, and raises <see cref="UnreadCountChanged"/> so the nav badge can update.
/// </summary>
public partial class InboxViewModel : ViewModelBase
{
    private readonly InboxService _inboxService = new();

    [ObservableProperty]
    private ObservableCollection<InboxItem> _items = new();

    [ObservableProperty]
    private int _unreadCount;

    [ObservableProperty]
    private bool _isEmpty = true;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    /// <summary>
    /// Raised whenever the unread count changes, so the host (nav badge) can react.
    /// </summary>
    public event Action<int>? UnreadCountChanged;

    /// <summary>
    /// Raised when the user asks to open an alert's source conversation. The argument is
    /// the source conversation stateId. Handled by the host.
    /// </summary>
    public event Action<string>? OpenSourceRequested;

    public ICommand RefreshCommand { get; }
    public ICommand MarkReadCommand { get; }
    public ICommand ArchiveCommand { get; }
    public ICommand OpenSourceCommand { get; }

    public InboxViewModel()
    {
        AutomatonDebug.Log("InboxViewModel: Constructor entered");

        RefreshCommand = new AsyncRelayCommand(LoadAsync);
        MarkReadCommand = new AsyncRelayCommand<InboxItem>(MarkReadAsync);
        ArchiveCommand = new AsyncRelayCommand<InboxItem>(ArchiveAsync);
        OpenSourceCommand = new RelayCommand<InboxItem>(OnOpenSource);

        SystemEvents.OnInboxItemAdded += OnInboxItemAdded;

        AutomatonDebug.Log("InboxViewModel: Constructor exiting");
    }

    private void OnInboxItemAdded(InboxItem item)
    {
        // Raised from a background scheduler thread — marshal to the UI thread.
        Dispatcher.UIThread.Post(() => _ = LoadAsync());
    }

    public async Task LoadAsync()
    {
        AutomatonDebug.Log("InboxViewModel.LoadAsync: Entry");

        IsLoading = true;
        HasError = false;
        try
        {
            // Show unread + read, but not archived.
            var unread = await _inboxService.ListAsync(InboxItemStatus.Unread.ToString());
            var read = await _inboxService.ListAsync(InboxItemStatus.Read.ToString());

            var combined = new ObservableCollection<InboxItem>();
            foreach (var item in unread)
            {
                combined.Add(item);
            }
            foreach (var item in read)
            {
                combined.Add(item);
            }

            Items = combined;
            IsEmpty = combined.Count == 0;
            UnreadCount = unread.Count;
            UnreadCountChanged?.Invoke(UnreadCount);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"InboxViewModel.LoadAsync: Failed - {ex.Message}");
            ErrorMessage = ex.Message;
            HasError = true;
        }
        finally
        {
            IsLoading = false;
            AutomatonDebug.Log($"InboxViewModel.LoadAsync: Exit - {Items.Count} item(s), {UnreadCount} unread");
        }
    }

    private async Task MarkReadAsync(InboxItem? item)
    {
        if (item == null)
        {
            return;
        }

        await _inboxService.MarkReadAsync(item.Id);
        await LoadAsync();
    }

    private async Task ArchiveAsync(InboxItem? item)
    {
        if (item == null)
        {
            return;
        }

        await _inboxService.ArchiveAsync(item.Id);
        await LoadAsync();
    }

    private void OnOpenSource(InboxItem? item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.SourceSessionId))
        {
            return;
        }

        // Mark read on open, then ask the host to navigate to the source conversation.
        _ = _inboxService.MarkReadAsync(item.Id).ContinueWith(_ =>
            Dispatcher.UIThread.Post(() => _ = LoadAsync()));
        OpenSourceRequested?.Invoke(item.SourceSessionId);
    }
}
