using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

public partial class CalendarViewModel : ViewModelBase
{
    private CalendarService? _calendarService;
    private string? _projectId;
    private readonly DispatcherTimer _clockTimer;
    private List<CalendarTask> _scheduledTasks = new();

    [ObservableProperty]
    private DateTime? _selectedDate = DateTime.Today;

    [ObservableProperty]
    private ObservableCollection<CalendarTask> _tasksForSelectedDate = new();

    [ObservableProperty]
    private ObservableCollection<CalendarTask> _upcomingTasks = new();

    [ObservableProperty]
    private ObservableCollection<CalendarTask> _watches = new();

    [ObservableProperty]
    private ObservableCollection<CalendarTask> _executedTasks = new();

    [ObservableProperty]
    private bool _showExecutedTasksPanel;

    [ObservableProperty]
    private bool _showTaskChat;

    [ObservableProperty]
    private string _currentTaskSessionId = string.Empty;

    [ObservableProperty]
    private int _totalTasks;

    [ObservableProperty]
    private string _clockText = string.Empty;

    [ObservableProperty]
    private string _clockDateText = string.Empty;

    [ObservableProperty]
    private string _nextFireTitle = "No scheduled watch";

    [ObservableProperty]
    private string _nextFireTimeText = string.Empty;

    [ObservableProperty]
    private string _nextFireCountdownText = "No pending fires";

    [ObservableProperty]
    private bool _hasNextFire;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _hasError;

    // Dialog state
    [ObservableProperty]
    private bool _showTaskEditor;

    [ObservableProperty]
    private bool _showDeleteConfirm;

    [ObservableProperty]
    private CalendarTask? _editingTask;     // existing task being edited, null = new task

    public string EditorDialogTitle => EditingTask == null ? "New Task" : "Edit Task";

    partial void OnEditingTaskChanged(CalendarTask? value)
    {
        OnPropertyChanged(nameof(EditorDialogTitle));
    }

    [ObservableProperty]
    private CalendarTask? _deletingTask;

    // Editor bindings
    [ObservableProperty]
    private string _editorTitle = string.Empty;

    [ObservableProperty]
    private string _editorDescription = string.Empty;

    [ObservableProperty]
    private DateTimeOffset? _editorDueDate = DateTimeOffset.Now;

    [ObservableProperty]
    private TimeSpan? _editorDueTime = TimeSpan.FromHours(9);

    [ObservableProperty]
    private bool _editorIsRecurring;

    [ObservableProperty]
    private int _editorRecurrenceIndex;  // 0=Daily, 1=Weekly, 2=Monthly

    [ObservableProperty]
    private string _editorEndAfterText = string.Empty;

    [ObservableProperty]
    private DateTimeOffset? _editorEndDate;

    /// <summary>
    /// Gets or sets the project ID this CalendarViewModel is associated with.
    /// </summary>
    public string? ProjectId
    {
        get => _projectId;
        set
        {
            if (SetProperty(ref _projectId, value))
            {
                _ = LoadTasksAsync();
            }
        }
    }

    public string? ProjectName { get; private set; }

    /// <summary>
    /// Raised when the user asks to open a watch's execution conversation. The argument is
    /// the watch's WatchSessionId. Handled by the host.
    /// </summary>
    public event Action<string>? OpenWatchSessionRequested;

    /// <summary>
    /// Raised when the user asks to open a task's execution conversation. The argument is
    /// the task's TaskSessionId. Handled by the host.
    /// </summary>
    public event Action<string>? OpenTaskSessionRequested;

    public ICommand RefreshCommand { get; }
    public ICommand OpenWatchSessionCommand { get; }
    public ICommand OpenTaskSessionCommand { get; }
    public ICommand ShowExecutedTasksCommand { get; }
    public ICommand OpenExecutedTaskChatCommand { get; }
    public ICommand BackToExecutedTasksCommand { get; }
    public ICommand AddTaskCommand { get; }
    public ICommand EditTaskCommand { get; }
    public ICommand DeleteTaskCommand { get; }
    public ICommand CompleteTaskCommand { get; }
    public ICommand CancelTaskCommand { get; }
    public ICommand SaveTaskCommand { get; }
    public ICommand CancelEditorCommand { get; }
    public ICommand ConfirmDeleteCommand { get; }
    public ICommand CancelDeleteCommand { get; }

    public CalendarViewModel()
    {
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClockAndCountdown();
        _clockTimer.Start();
        UpdateClockAndCountdown();

        RefreshCommand = new AsyncRelayCommand(LoadTasksAsync);
        OpenWatchSessionCommand = new RelayCommand<CalendarTask>(OnOpenWatchSession);
        OpenTaskSessionCommand = new RelayCommand<CalendarTask>(OnOpenTaskSession);
        ShowExecutedTasksCommand = new RelayCommand(OnShowExecutedTasks);
        OpenExecutedTaskChatCommand = new RelayCommand<CalendarTask>(OnOpenExecutedTaskChat);
        BackToExecutedTasksCommand = new RelayCommand(OnBackToExecutedTasks);
        AddTaskCommand = new RelayCommand(OnAddTask);
        EditTaskCommand = new RelayCommand<CalendarTask>(OnEditTask);
        DeleteTaskCommand = new RelayCommand<CalendarTask>(OnDeleteTask);
        CompleteTaskCommand = new AsyncRelayCommand<CalendarTask>(CompleteTaskAsync);
        CancelTaskCommand = new AsyncRelayCommand<CalendarTask>(CancelTaskAsync);
        SaveTaskCommand = new AsyncRelayCommand(SaveTaskAsync);
        CancelEditorCommand = new RelayCommand(CancelEditor);
        ConfirmDeleteCommand = new AsyncRelayCommand(ConfirmDeleteAsync);
        CancelDeleteCommand = new RelayCommand(CancelDelete);
    }

    partial void OnWatchesChanged(ObservableCollection<CalendarTask> value)
    {
        UpdateClockAndCountdown();
    }

    partial void OnUpcomingTasksChanged(ObservableCollection<CalendarTask> value)
    {
        UpdateClockAndCountdown();
    }

    public async Task InitializeForProjectAsync(string workingDirectory, string projectId, string projectName)
    {
        ProjectName = projectName;
        _projectId = projectId;
        _calendarService = new CalendarService();
        await LoadTasksAsync();
    }

    partial void OnSelectedDateChanged(DateTime? value)
    {
        _ = LoadTasksForDateAsync();
    }

    private async Task LoadTasksAsync()
    {
        if (_calendarService == null) return;

        IsLoading = true;
        HasError = false;
        try
        {
            await LoadTasksForDateAsync();

            // Load upcoming tasks (next 30 days)
            var upcoming = await _calendarService.ListTasksAsync(
                DateTime.Today, DateTime.Today.AddDays(30), "pending");
            UpcomingTasks = new ObservableCollection<CalendarTask>(upcoming);

            // Keep the header countdown independent from the side panel's
            // 30-day display range and selected-day refresh.
            _scheduledTasks = (await _calendarService.ListTasksAsync(
                    DateTime.Today, DateTime.Today.AddYears(1), "pending"))
                .Where(t => !t.IsWatch)
                .ToList();

            TotalTasks = TasksForSelectedDate.Count;

            // Load AI watches via a raw query (no recurrence expansion — see ListWatchesAsync).
            var watches = await _calendarService.ListWatchesAsync();
            Watches = new ObservableCollection<CalendarTask>(watches);
            UpdateClockAndCountdown();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            HasError = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task LoadTasksForDateAsync()
    {
        if (_calendarService == null || !SelectedDate.HasValue) return;

        var date = SelectedDate.Value.Date;
        var tasks = await _calendarService.ListTasksAsync(date, date, "pending");
        TasksForSelectedDate = new ObservableCollection<CalendarTask>(tasks);
        TotalTasks = tasks.Count;
    }

    private void OnOpenWatchSession(CalendarTask? watch)
    {
        if (watch == null || string.IsNullOrWhiteSpace(watch.WatchSessionId))
        {
            return;
        }

        OpenWatchSessionRequested?.Invoke(watch.WatchSessionId);
    }

    private void OnOpenTaskSession(CalendarTask? task)
    {
        if (task == null || string.IsNullOrWhiteSpace(task.TaskSessionId))
        {
            return;
        }

        OpenTaskSessionRequested?.Invoke(task.TaskSessionId);
    }

    private async void OnShowExecutedTasks()
    {
        if (_calendarService == null) return;

        IsLoading = true;
        try
        {
            // Load executed tasks from past 30 days
            var executed = await _calendarService.ListExecutedTasksAsync(
                DateTime.Today.AddDays(-30), DateTime.Today);
            ExecutedTasks = new ObservableCollection<CalendarTask>(executed);
            ShowExecutedTasksPanel = true;
            ShowTaskChat = false;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void OnOpenExecutedTaskChat(CalendarTask? task)
    {
        if (task == null || string.IsNullOrWhiteSpace(task.TaskSessionId))
        {
            return;
        }

        CurrentTaskSessionId = task.TaskSessionId;
        ShowExecutedTasksPanel = false;
        ShowTaskChat = true;
    }

    private void OnBackToExecutedTasks()
    {
        ShowTaskChat = false;
        ShowExecutedTasksPanel = true;
        CurrentTaskSessionId = string.Empty;
    }

    private void UpdateClockAndCountdown()
    {
        var nowLocal = DateTime.Now;
        var nowUtc = DateTime.UtcNow;

        ClockText = nowLocal.ToString("HH:mm:ss");
        ClockDateText = nowLocal.ToString("dddd, MMMM d");

        var nextWatch = Watches
            .Where(w => w.Status == CalendarTaskStatus.Pending && w.NextRunAt.HasValue)
            .Select(w => new
            {
                Title = string.IsNullOrWhiteSpace(w.Title) ? "Untitled watch" : w.Title,
                Kind = "AI watch",
                TimeLabel = "fires at",
                OccursAtUtc = NormalizeUtc(w.NextRunAt!.Value)
            })
            .Where(x => x.OccursAtUtc > nowUtc.AddSeconds(-30));

        var scheduledTasks = _scheduledTasks.Count > 0
            ? _scheduledTasks
            : UpcomingTasks.Where(t => !t.IsWatch);

        var nextTask = scheduledTasks
            .Where(t => t.Status == CalendarTaskStatus.Pending)
            .Select(t => new
            {
                Title = string.IsNullOrWhiteSpace(t.Title) ? "Untitled task" : t.Title,
                Kind = "Task",
                TimeLabel = "due at",
                OccursAtUtc = GetTaskDueLocal(t).ToUniversalTime()
            })
            .Where(x => x.OccursAtUtc > nowUtc.AddSeconds(-30));

        var next = nextWatch
            .Concat(nextTask)
            .OrderBy(x => x.OccursAtUtc)
            .FirstOrDefault();

        if (next == null)
        {
            HasNextFire = false;
            NextFireTitle = "No scheduled item";
            NextFireTimeText = string.Empty;
            NextFireCountdownText = "No pending schedule";
            return;
        }

        HasNextFire = true;
        NextFireTitle = $"{next.Kind}: {next.Title}";

        var localFireTime = next.OccursAtUtc.ToLocalTime();
        NextFireTimeText = $"{next.TimeLabel} {localFireTime:HH:mm:ss}";

        var remaining = next.OccursAtUtc - nowUtc;
        if (remaining <= TimeSpan.Zero)
        {
            NextFireCountdownText = "Due now";
            return;
        }

        NextFireCountdownText = FormatCountdown(remaining);
    }

    private static DateTime NormalizeUtc(DateTime value)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
    }

    private static string FormatCountdown(TimeSpan remaining)
    {
        if (remaining.TotalDays >= 1)
        {
            return $"{(int)remaining.TotalDays}d {remaining.Hours:D2}h {remaining.Minutes:D2}m";
        }

        if (remaining.TotalHours >= 1)
        {
            return $"{(int)remaining.TotalHours}h {remaining.Minutes:D2}m {remaining.Seconds:D2}s";
        }

        return $"{remaining.Minutes:D2}m {remaining.Seconds:D2}s";
    }

    private static DateTime GetTaskDueLocal(CalendarTask task)
    {
        var due = task.DueDate.Date;
        if (!string.IsNullOrWhiteSpace(task.DueTime) &&
            TimeSpan.TryParse(task.DueTime, out var dueTime))
        {
            due = due.Add(dueTime);
        }

        return DateTime.SpecifyKind(due, DateTimeKind.Local);
    }

    private void OnAddTask()
    {
        EditingTask = null;
        EditorTitle = string.Empty;
        EditorDescription = string.Empty;
        EditorDueDate = SelectedDate.HasValue
            ? new DateTimeOffset(SelectedDate.Value)
            : DateTimeOffset.Now;
        EditorDueTime = TimeSpan.FromHours(9);
        EditorIsRecurring = false;
        EditorRecurrenceIndex = 0;
        EditorEndAfterText = string.Empty;
        EditorEndDate = null;
        ShowTaskEditor = true;
    }

    private void OnEditTask(CalendarTask? task)
    {
        if (task == null) return;
        EditingTask = task;
        EditorTitle = task.Title;
        EditorDescription = task.Description ?? string.Empty;
        EditorDueDate = new DateTimeOffset(task.DueDate);
        EditorDueTime = string.IsNullOrEmpty(task.DueTime)
            ? TimeSpan.FromHours(9)
            : TimeSpan.Parse(task.DueTime);
        EditorIsRecurring = task.TaskType == CalendarTaskType.Recurring;
        EditorRecurrenceIndex = task.Recurrence switch
        {
            RecurrenceType.Weekly => 1,
            RecurrenceType.Monthly => 2,
            _ => 0
        };
        EditorEndAfterText = task.EndAfter?.ToString() ?? string.Empty;
        EditorEndDate = task.EndDate.HasValue
            ? new DateTimeOffset(task.EndDate.Value)
            : null;
        ShowTaskEditor = true;
    }

    private void OnDeleteTask(CalendarTask? task)
    {
        if (task == null) return;
        DeletingTask = task;
        ShowDeleteConfirm = true;
    }

    private async Task CompleteTaskAsync(CalendarTask? task)
    {
        if (task == null || _calendarService == null) return;
        try
        {
            if (task.TaskType == CalendarTaskType.Recurring)
                await _calendarService.CompleteTaskAsync(task.Id, task.DueDate);
            else
                await _calendarService.CompleteTaskAsync(task.Id);
            await LoadTasksAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            HasError = true;
        }
    }

    private async Task CancelTaskAsync(CalendarTask? task)
    {
        if (task == null || _calendarService == null) return;
        try
        {
            await _calendarService.CancelTaskAsync(task.Id);
            await LoadTasksAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            HasError = true;
        }
    }

    private async Task SaveTaskAsync()
    {
        if (_calendarService == null)
        {
            AutomatonDebug.Log("[CalendarVM] SaveTaskAsync: _calendarService is null!");
            ErrorMessage = "Calendar service not initialized. Please try again.";
            HasError = true;
            return;
        }
        try
        {
            HasError = false;
            ErrorMessage = string.Empty;
            AutomatonDebug.Log($"[CalendarVM] SaveTaskAsync: EditorTitle='{EditorTitle}', EditingTask={EditingTask?.Id}");
            if (string.IsNullOrWhiteSpace(EditorTitle))
            {
                ErrorMessage = "Title is required.";
                HasError = true;
                AutomatonDebug.Log("[CalendarVM] SaveTaskAsync: Title is empty, returning");
                return;
            }

            if (!EditorDueDate.HasValue)
            {
                ErrorMessage = "Date is required.";
                HasError = true;
                AutomatonDebug.Log("[CalendarVM] SaveTaskAsync: DueDate is null, returning");
                return;
            }

            var recurrenceIndex = EditorIsRecurring ? EditorRecurrenceIndex : 0;
            RecurrenceType? recurrence = recurrenceIndex switch
            {
                0 when EditorIsRecurring => RecurrenceType.Daily,
                1 when EditorIsRecurring => RecurrenceType.Weekly,
                2 when EditorIsRecurring => RecurrenceType.Monthly,
                _ => null
            };

            int? endAfter = null;
            if (!string.IsNullOrWhiteSpace(EditorEndAfterText) && int.TryParse(EditorEndAfterText, out var ea))
                endAfter = ea;

            if (EditingTask != null)
            {
                // Update existing
                var updates = new CalendarTask
                {
                    Id = EditingTask.Id,
                    Title = EditorTitle,
                    Description = EditorDescription,
                    DueDate = EditorDueDate.Value.Date,
                    DueTime = EditorDueTime?.ToString(@"hh\:mm"),
                    Recurrence = recurrence,
                    EndAfter = endAfter,
                    EndDate = EditorEndDate?.Date
                };
                AutomatonDebug.Log($"[CalendarVM] SaveTaskAsync: Updating task {updates.Id}: {updates.Title}, DueDate={updates.DueDate:yyyy-MM-dd}");
                await _calendarService.UpdateTaskAsync(updates);
            }
            else
            {
                // Create new
                var task = new CalendarTask
                {
                    TaskType = EditorIsRecurring ? CalendarTaskType.Recurring : CalendarTaskType.OneOff,
                    Title = EditorTitle,
                    Description = EditorDescription,
                    DueDate = EditorDueDate.Value.Date,
                    DueTime = EditorDueTime?.ToString(@"hh\:mm"),
                    Recurrence = recurrence,
                    EndAfter = endAfter,
                    EndDate = EditorEndDate?.Date
                };
                AutomatonDebug.Log($"[CalendarVM] SaveTaskAsync: Creating task: {task.Title}, DueDate={task.DueDate:yyyy-MM-dd}, Type={task.TaskType}");
                await _calendarService.CreateTaskAsync(task);
                AutomatonDebug.Log($"[CalendarVM] SaveTaskAsync: Task created with Id={task.Id}");
            }

            ShowTaskEditor = false;
            AutomatonDebug.Log("[CalendarVM] SaveTaskAsync: Refreshing tasks...");
            await LoadTasksAsync();
            AutomatonDebug.Log("[CalendarVM] SaveTaskAsync: Done, tasks count=" + TasksForSelectedDate.Count);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[CalendarVM] SaveTaskAsync failed: {ex}");
            ErrorMessage = ex.Message;
            HasError = true;
        }
    }

    private void CancelEditor()
    {
        ShowTaskEditor = false;
        EditingTask = null;
    }

    private async Task ConfirmDeleteAsync()
    {
        if (DeletingTask == null || _calendarService == null) return;
        try
        {
            await _calendarService.DeleteTaskAsync(DeletingTask.Id);
            ShowDeleteConfirm = false;
            DeletingTask = null;
            await LoadTasksAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            HasError = true;
        }
    }

    private void CancelDelete()
    {
        ShowDeleteConfirm = false;
        DeletingTask = null;
    }
}
