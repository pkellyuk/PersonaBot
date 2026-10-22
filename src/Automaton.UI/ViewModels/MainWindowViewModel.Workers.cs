using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.Core.Services.Workers;
using Automaton.UI.Models;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

/// <summary>One background worker as the chat's panel draws it.</summary>
public sealed class BackgroundWorkerLine
{
    public BackgroundWorkerLine(BackgroundWorker worker)
    {
        if (worker == null)
        {
            throw new ArgumentNullException(nameof(worker));
        }

        Id = worker.Id;
        WorkerStateId = worker.WorkerStateId;
        Title = worker.Title;
        IsRunning = worker.IsRunning;
        var elapsed = (worker.FinishedAt ?? DateTimeOffset.UtcNow) - worker.StartedAt;
        var time = elapsed.TotalMinutes >= 1 ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s" : $"{elapsed.Seconds}s";
        Detail = worker.IsRunning
            ? $"{worker.Activity} · {time}"
            : $"{worker.Status} · {time}{(worker.Reported ? string.Empty : " · reporting back…")}";
        Mark = worker.Status switch
        {
            BackgroundWorkerStatus.Running => "▶",
            BackgroundWorkerStatus.Succeeded => "✓",
            BackgroundWorkerStatus.Stopped => "■",
            _ => "✗"
        };
    }

    public string Id { get; }

    public string WorkerStateId { get; }

    public string Title { get; }

    public string Detail { get; }

    public string Mark { get; }

    public bool IsRunning { get; }
}

public partial class MainWindowViewModel
{
    // ============================================================================
    // BACKGROUND WORKERS
    //
    // The workers the open chat started with the background_worker tool (cloud models only),
    // listed above the message box while it has any: what each is doing, and Open / Stop.
    // Their reports arrive in the chat as messages; this panel only shows progress.
    // ============================================================================

    public ObservableCollection<BackgroundWorkerLine> ChatWorkers { get; } = new();

    [ObservableProperty]
    private bool _hasChatWorkers;

    [ObservableProperty]
    private string _chatWorkersSummary = string.Empty;

    [ObservableProperty]
    private bool _hasFinishedChatWorkers;

    private BackgroundWorkerService? _backgroundWorkers;
    private bool _backgroundWorkersHooked;

    private BackgroundWorkerService? BackgroundWorkers()
    {
        if (_backgroundWorkersHooked)
        {
            return _backgroundWorkers;
        }

        _backgroundWorkersHooked = true;
        _backgroundWorkers = _serviceProvider?.GetService<BackgroundWorkerService>();
        if (_backgroundWorkers != null)
        {
            _backgroundWorkers.Changed += worker => Dispatcher.UIThread.Post(() => SyncChatWorkers(_currentChatSession));
        }

        AutomatonDebug.Log($"[WORKERS] BackgroundWorkers: service {(_backgroundWorkers == null ? "not available" : "hooked")}");
        return _backgroundWorkers;
    }

    /// <summary>The chat a worker's chat was opened from, for the header's Back button.</summary>
    private Models.MenuItemModel? _workerReturnItem;

    [ObservableProperty]
    private bool _canReturnFromWorker;

    [ObservableProperty]
    private string _workerReturnLabel = "Back";

    /// <summary>Shows the workers the session's chat started.</summary>
    private void SyncChatWorkers(ChatSessionState? session)
    {
        // Back is offered only while a worker's chat is on screen; going anywhere else drops it.
        CanReturnFromWorker = _workerReturnItem != null &&
                              session?.Key?.StartsWith(WorkerViewKeyPrefix, StringComparison.Ordinal) == true;

        var service = BackgroundWorkers();
        var workers = service == null || session == null
            ? Array.Empty<BackgroundWorker>()
            : service.ForChat(GetConversationStateId(session)).ToArray();

        ChatWorkers.Clear();
        foreach (var worker in workers)
        {
            ChatWorkers.Add(new BackgroundWorkerLine(worker));
        }

        var running = workers.Count(worker => worker.IsRunning);
        HasFinishedChatWorkers = workers.Any(worker => !worker.IsRunning);
        ChatWorkersSummary = workers.Length == 0
            ? string.Empty
            : running > 0 ? $"{running} running, {workers.Length - running} finished" : $"{workers.Length} finished";
        HasChatWorkers = workers.Length > 0;
    }

    /// <summary>The session key OpenWorkerConversationAsync gives a worker's chat.</summary>
    private const string WorkerViewKeyPrefix = "director-worker-view:";

    [RelayCommand]
    private async Task OpenBackgroundWorkerAsync(string? workerStateId)
    {
        AutomatonDebug.Log($"[WORKERS] OpenBackgroundWorkerAsync: {workerStateId}, from {SelectedMenuItem?.Label ?? "(none)"}");
        if (string.IsNullOrWhiteSpace(workerStateId))
        {
            return;
        }

        // Remember the chat being left, so the worker's chat can offer a way back to it.
        if (SelectedMenuItem is { ViewType: "ProjectThread" } current &&
            _currentChatSession?.Key?.StartsWith(WorkerViewKeyPrefix, StringComparison.Ordinal) != true)
        {
            _workerReturnItem = current;
            WorkerReturnLabel = $"← Back to {current.Label}";
        }

        await OpenWorkerConversationAsync(workerStateId);

        // The saved chat's display name is not read back on load, so the header would say
        // "Director worker" twice; name it from the worker itself.
        ActiveProjectName = "Background worker";
        var worker = BackgroundWorkers()?.ForChatOrAny(workerStateId);
        if (worker != null)
        {
            ActiveThreadName = worker.Title;
        }

        SyncChatWorkers(_currentChatSession);
    }

    [RelayCommand]
    private async Task ReturnFromWorkerAsync()
    {
        var item = _workerReturnItem;
        AutomatonDebug.Log($"[WORKERS] ReturnFromWorkerAsync: back to {item?.Label ?? "(nothing remembered)"}");
        _workerReturnItem = null;
        CanReturnFromWorker = false;
        if (item == null)
        {
            return;
        }

        SelectMenuItem(item, suppressNavigation: true);
        await HandleSelectedMenuItemChangedAsync(item);
    }

    /// <summary>The panel's Clear finished: drops finished workers from this chat's list.</summary>
    [RelayCommand]
    private void ClearFinishedWorkers()
    {
        var session = _currentChatSession;
        var removed = session == null ? 0 : BackgroundWorkers()?.ClearFinished(GetConversationStateId(session)) ?? 0;
        AutomatonDebug.Log($"[WORKERS] ClearFinishedWorkers: {session?.Key ?? "(no chat)"} - removed {removed}");
        SyncChatWorkers(session);
        StatusText = removed == 0 ? "No finished workers to clear." : $"Cleared {removed} finished worker(s).";
    }

    [RelayCommand]
    private void StopBackgroundWorker(string? workerId)
    {
        var stopped = BackgroundWorkers()?.Stop(workerId) == true;
        AutomatonDebug.Log($"[WORKERS] StopBackgroundWorker: {workerId} -> {stopped}");
        StatusText = stopped ? "Stopping the worker…" : "That worker has already finished.";
    }
}
