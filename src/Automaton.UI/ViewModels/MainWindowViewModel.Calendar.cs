using System.Collections.ObjectModel;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The "Scheduled tasks in this chat" cards shown inside a conversation: every calendar task whose
/// target is the chat currently open. Refreshes whenever the calendar changes or the chat switches.
/// </summary>
public partial class MainWindowViewModel
{
    [ObservableProperty] private ObservableCollection<CalendarTaskItemViewModel> _chatCalendarTasks = new();

    public bool HasChatCalendarTasks => ChatCalendarTasks.Count > 0;

    private void OnChatCalendarChanged()
    {
        Dispatcher.UIThread.Post(() => RefreshChatCalendarAsync().FireAndForget());
    }

    private async Task RefreshChatCalendarAsync()
    {
        var session = _currentChatSession;
        var stateId = session?.PersistencePath;
        AutomatonDebug.Log($"MainWindowViewModel.RefreshChatCalendarAsync: Entry - stateId={stateId}");
        try
        {
            if (stateId == null)
            {
                ChatCalendarTasks = new();
                OnPropertyChanged(nameof(HasChatCalendarTasks));
                AutomatonDebug.Log("MainWindowViewModel.RefreshChatCalendarAsync: Exit - no chat open");
                return;
            }

            var service = new CalendarService();
            var tasks = await service.ListAllAsync();
            if (!ReferenceEquals(session, _currentChatSession))
            {
                AutomatonDebug.Log("MainWindowViewModel.RefreshChatCalendarAsync: Exit - chat changed while loading");
                return;
            }

            var mine = tasks
                .Where(t => (t.Schedule.TargetSessionId ?? service.ResolveStateId(t.SourceSessionId)) == stateId)
                .Select(t => new CalendarTaskItemViewModel(t));
            ChatCalendarTasks = new(mine);
            OnPropertyChanged(nameof(HasChatCalendarTasks));
            AutomatonDebug.Log($"MainWindowViewModel.RefreshChatCalendarAsync: Exit - {ChatCalendarTasks.Count} tasks target {stateId}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"MainWindowViewModel.RefreshChatCalendarAsync: {ex.Message}");
        }
    }

    [RelayCommand]
    private Task OpenChatCalendarTaskAsync(string taskId)
    {
        return ShowCalendarTaskAsync(taskId, edit: false);
    }

    [RelayCommand]
    private Task EditChatCalendarTaskAsync(string taskId)
    {
        return ShowCalendarTaskAsync(taskId, edit: true);
    }

    /// <summary>Navigates to the Calendar view with the given task selected (and optionally its editor open).</summary>
    private async Task ShowCalendarTaskAsync(string taskId, bool edit)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        AutomatonDebug.Log($"MainWindowViewModel.ShowCalendarTaskAsync: Entry - taskId={taskId}, edit={edit}");
        var item = EnumerateMenuItems(MenuItems).FirstOrDefault(i => i.ViewType == "Calendar");
        if (item == null)
        {
            AutomatonDebug.LogWarning("MainWindowViewModel.ShowCalendarTaskAsync: Exit - no Calendar menu item");
            return;
        }

        SelectMenuItem(item, suppressNavigation: true);
        await HandleSelectedMenuItemChangedAsync(item);
        if (CalendarViewModel != null)
        {
            await CalendarViewModel.SelectTaskAsync(taskId, edit);
        }

        AutomatonDebug.Log($"MainWindowViewModel.ShowCalendarTaskAsync: Exit - taskId={taskId}");
    }

    /// <summary>How long a first click on Delete waits for the second before it resets.</summary>
    private static readonly TimeSpan CalendarDeleteConfirmWindow = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Deletes a scheduled task from its chat card, on the second click: the first turns the
    /// button into "Really delete?" for a few seconds, because a delete cannot be undone.
    /// </summary>
    [RelayCommand]
    private async Task DeleteChatCalendarTaskAsync(CalendarTaskItemViewModel? item)
    {
        if (item == null)
        {
            return;
        }

        var taskId = item.Task.Id;
        if (!item.IsConfirmingDelete)
        {
            item.IsConfirmingDelete = true;
            AutomatonDebug.Log($"MainWindowViewModel.DeleteChatCalendarTaskAsync: waiting for confirmation - taskId={taskId}");
            DispatcherTimer.RunOnce(() =>
            {
                if (item.IsConfirmingDelete)
                {
                    item.IsConfirmingDelete = false;
                    AutomatonDebug.Log($"MainWindowViewModel.DeleteChatCalendarTaskAsync: confirmation lapsed - taskId={taskId}");
                }
            }, CalendarDeleteConfirmWindow);
            return;
        }

        item.IsConfirmingDelete = false;
        AutomatonDebug.Log($"MainWindowViewModel.DeleteChatCalendarTaskAsync: Entry - deleting taskId={taskId}, title={item.Task.Title}, busy={item.IsBusy}");
        try
        {
            // The card list refreshes itself from the calendar's Changed event.
            await new CalendarService().DeleteTaskAsync(taskId);
            AutomatonDebug.Log($"MainWindowViewModel.DeleteChatCalendarTaskAsync: Exit - deleted {taskId}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MainWindowViewModel.DeleteChatCalendarTaskAsync: could not delete {taskId}: {ex.Message}");
            AddErrorMessage($"Could not delete the scheduled task: {ex.Message}");
        }
    }

    /// <summary>Runs the task now, whatever its schedule, as the Calendar page's Run now does.</summary>
    [RelayCommand]
    private async Task RunChatCalendarTaskNowAsync(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        AutomatonDebug.Log($"MainWindowViewModel.RunChatCalendarTaskNowAsync: Entry - taskId={taskId}");
        try
        {
            var scheduler = _serviceProvider?.GetService<CalendarSchedulerService>();
            if (scheduler == null)
            {
                AutomatonDebug.LogWarning($"MainWindowViewModel.RunChatCalendarTaskNowAsync: Exit - taskId={taskId}, no scheduler");
                StatusText = "The scheduler is not available, so the task cannot run now.";
                return;
            }

            if (scheduler.IsTaskRunning(taskId))
            {
                AutomatonDebug.Log($"MainWindowViewModel.RunChatCalendarTaskNowAsync: Exit - taskId={taskId} is already running");
                StatusText = "That task is already running.";
                return;
            }

            var started = await scheduler.RunNowAsync(taskId);
            StatusText = started ? "Scheduled task started." : "The task could not be started - it may already be running.";
            AutomatonDebug.Log($"MainWindowViewModel.RunChatCalendarTaskNowAsync: Exit - taskId={taskId}, started={started}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MainWindowViewModel.RunChatCalendarTaskNowAsync: {ex.Message}");
            AddErrorMessage(ex.Message);
        }
    }

    [RelayCommand]
    private async Task PauseChatCalendarTaskAsync(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        AutomatonDebug.Log($"MainWindowViewModel.PauseChatCalendarTaskAsync: Entry - taskId={taskId}");
        try
        {
            var service = new CalendarService();
            var task = await service.GetTaskAsync(taskId);
            if (task == null)
            {
                AutomatonDebug.LogWarning($"MainWindowViewModel.PauseChatCalendarTaskAsync: Exit - taskId={taskId} not found");
                return;
            }

            if (task.Status is CalendarTaskStatus.Completed or CalendarTaskStatus.Cancelled)
            {
                AutomatonDebug.Log($"MainWindowViewModel.PauseChatCalendarTaskAsync: Exit - taskId={taskId} is {task.Status}; nothing to toggle");
                return;
            }

            var resume = task.Status == CalendarTaskStatus.Paused;
            if (resume)
            {
                await service.ResumeAsync(taskId);
            }
            else
            {
                await service.SetStatusAsync(taskId, CalendarTaskStatus.Paused);
            }

            AutomatonDebug.Log($"MainWindowViewModel.PauseChatCalendarTaskAsync: Exit - taskId={taskId} {(resume ? "resumed" : "paused")}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"MainWindowViewModel.PauseChatCalendarTaskAsync: {ex.Message}");
            AddErrorMessage(ex.Message);
        }
    }
}
