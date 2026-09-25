using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The Calendar screen: an agenda (or month grid) of every schedule, a details pane with run history
/// and controls, and one editor shared by human-created and LLM-created tasks. All scheduling maths
/// comes from <see cref="CalendarSchedule"/> so the screen never disagrees with the scheduler.
/// </summary>
public partial class CalendarViewModel : ViewModelBase, IDisposable
{
    private const string KindOnce = "Once";
    private const string KindRepeating = "Repeating";
    private const string KindCheck = "Periodic check";
    private const string EndNever = "Never";
    private const string EndAfterRuns = "After runs";
    private const string EndOnDate = "On date";
    private const string NotifyChanges = "Meaningful changes";
    private const string NotifyAll = "Every result";
    private const string NotifyFailures = "Failures only";
    private const string NotifyCustom = "Custom criteria";
    private const string MissedRunOnce = "Run once on return";
    private const string MissedSkip = "Skip missed runs";

    private static readonly string[] EditorDerivedProperties =
    [
        nameof(IsRepeating), nameof(IsCheck), nameof(ShowInterval), nameof(CanUseWeekdays), nameof(EndByCount), nameof(EndByDate), nameof(CustomNotifications)
    ];

    private static readonly string[] SelectionDerivedProperties =
    [
        nameof(HasSelection), nameof(PauseLabel), nameof(SelectedInstructions), nameof(SelectedBaseline), nameof(SelectedNotification),
        nameof(SelectedStop), nameof(IsRunning), nameof(CanPause), nameof(CanSkip)
    ];

    private readonly CalendarService _calendar = new();
    private readonly DispatcherTimer _timer;
    private CalendarSchedulerService? _scheduler;
    private List<CalendarTask> _all = new();
    private Dictionary<string, string?> _targets = new();
    private bool _refreshing;
    private bool _refreshAgain;
    private bool _active;
    private CalendarTask? _editing;
    private string? _defaultThread;

    public event Action<string>? OpenWatchSessionRequested;
    public event Action<string>? OpenTaskSessionRequested;

    [ObservableProperty] private ObservableCollection<CalendarTaskItemViewModel> _tasks = new();
    [ObservableProperty] private CalendarTaskItemViewModel? _selectedTask;
    [ObservableProperty] private ObservableCollection<CalendarRun> _runs = new();
    [ObservableProperty] private ObservableCollection<CalendarThreadChoice> _threads = new();
    [ObservableProperty] private ObservableCollection<CalendarThreadChoice> _filteredThreads = new();
    [ObservableProperty] private CalendarThreadChoice? _threadFilter;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _statusFilter = "Active";
    [ObservableProperty] private bool _monthMode;
    [ObservableProperty] private DateTime _selectedDate = DateTime.Today;
    [ObservableProperty] private ObservableCollection<CalendarDay> _monthDays = new();
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private bool _showTaskEditor;
    [ObservableProperty] private string _editorTitle = string.Empty;
    [ObservableProperty] private string _editorDescription = string.Empty;
    [ObservableProperty] private CalendarThreadChoice? _editorThread;
    [ObservableProperty] private string _threadSearch = string.Empty;
    [ObservableProperty] private DateTimeOffset? _editorDueDate = DateTimeOffset.Now;
    [ObservableProperty] private TimeSpan? _editorDueTime = TimeSpan.FromHours(9);
    [ObservableProperty] private string _editorTimeZone = TimeZoneInfo.Local.Id;
    [ObservableProperty] private string _editorKind = KindOnce;
    [ObservableProperty] private string _editorRecurrence = "Daily";
    [ObservableProperty] private int _editorInterval = 1;
    [ObservableProperty] private bool _editorWeekdays;
    [ObservableProperty] private bool _editorRunWithoutAsking;
    [ObservableProperty] private string _editorEndMode = EndNever;
    [ObservableProperty] private int _editorEndCount = 10;
    [ObservableProperty] private DateTimeOffset? _editorEndDate;
    [ObservableProperty] private string _editorStopCondition = string.Empty;
    [ObservableProperty] private string _editorNotify = NotifyChanges;
    [ObservableProperty] private string _editorNotifyCriteria = string.Empty;
    [ObservableProperty] private string _editorBaseline = string.Empty;
    [ObservableProperty] private string _editorMissed = MissedRunOnce;
    [ObservableProperty] private string _editorError = string.Empty;
    [ObservableProperty] private string _previewText = string.Empty;
    [ObservableProperty] private bool _isSaving;
    [ObservableProperty] private bool _showNextEditor;
    [ObservableProperty] private DateTimeOffset? _nextDate = DateTimeOffset.Now;
    [ObservableProperty] private TimeSpan? _nextTime = TimeSpan.FromHours(9);

    public string[] StatusFilters { get; } = ["Active", "All", "Needs attention", "Paused", "Finished", "Cancelled"];
    public string[] Kinds { get; } = [KindOnce, KindRepeating, KindCheck];
    public string[] Recurrences { get; } = ["Minutely", "Hourly", "Daily", "Weekly", "Monthly"];
    public string[] EndModes { get; } = [EndNever, EndAfterRuns, EndOnDate];
    public string[] Notifications { get; } = [NotifyChanges, NotifyAll, NotifyFailures, NotifyCustom];
    public string[] MissedPolicies { get; } = [MissedRunOnce, MissedSkip];
    public string[] TimeZones { get; } = TimeZoneInfo.GetSystemTimeZones().Select(z => z.Id).ToArray();

    public bool HasSelection => SelectedTask != null;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasEditorError => !string.IsNullOrWhiteSpace(EditorError);
    public bool IsEmpty => Tasks.Count == 0;
    public bool HistoryEmpty => Runs.Count == 0;
    public bool IsRepeating => EditorKind == KindRepeating;
    public bool IsCheck => EditorKind == KindCheck;
    public bool ShowInterval => EditorKind != KindOnce;
    public bool CanUseWeekdays => IsRepeating && EditorRecurrence == "Daily";
    public bool EndByCount => EditorEndMode == EndAfterRuns;
    public bool EndByDate => EditorEndMode == EndOnDate;
    public bool CustomNotifications => EditorNotify == NotifyCustom;
    public string EditorHeading => _editing == null ? "Schedule a task" : "Edit schedule";
    public string MonthTitle => SelectedDate.ToString("MMMM yyyy");
    public string PauseLabel => SelectedTask?.Task.Status == CalendarTaskStatus.Paused ? "Resume" : "Pause";

    public string SchedulerText => _scheduler?.IsRunning == true
        ? "Scheduler running · Tasks run while this host is awake"
        : "Scheduler unavailable · Scheduled work will not run";

    public string SummaryText =>
        $"{_all.Count(t => t.Status == CalendarTaskStatus.Pending)} active · {_all.Count(t => t.Status == CalendarTaskStatus.Paused)} paused · {Tasks.Count} shown";

    public string SelectedInstructions
    {
        get
        {
            if (SelectedTask == null)
            {
                return string.Empty;
            }

            return SelectedTask.Task.IsWatch ? SelectedTask.Task.Objective ?? string.Empty : SelectedTask.Task.Description ?? string.Empty;
        }
    }

    public string SelectedBaseline => SelectedTask?.Task.LastObservation ?? "No observation recorded yet.";

    public string SelectedNotification
    {
        get
        {
            if (SelectedTask == null)
            {
                return NotifyChanges;
            }

            return SelectedTask.Task.Schedule.NotificationPolicy switch
            {
                "all" => NotifyAll,
                "failures" => NotifyFailures,
                "custom" => SelectedTask.Task.NotifyCriteria ?? NotifyCustom,
                _ => NotifyChanges
            };
        }
    }

    public string SelectedStop => SelectedTask?.Task.StopCondition ?? "No conditional stop";
    public bool IsRunning => SelectedTask?.IsBusy == true;
    public bool CanPause => SelectedTask?.Task.Status is CalendarTaskStatus.Pending or CalendarTaskStatus.Paused;
    public bool CanSkip => SelectedTask?.Task.Status == CalendarTaskStatus.Pending && !IsRunning;

    public CalendarViewModel()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _timer.Tick += OnTimerTick;
        PropertyChanged += OnOwnPropertyChanged;
    }

    private async void OnTimerTick(object? sender, EventArgs e)
    {
        if (!_active)
        {
            return;
        }

        await RefreshAsync();
    }

    private void OnOwnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == null || !e.PropertyName.StartsWith("Editor", StringComparison.Ordinal))
        {
            return;
        }

        if (e.PropertyName is nameof(EditorError) or nameof(EditorHeading))
        {
            return;
        }

        UpdatePreview();
    }

    // ── Lifecycle ─────────────────────────────────────────────────────

    public void Activate()
    {
        if (_active)
        {
            return;
        }

        AutomatonDebug.Log("CalendarViewModel.Activate: Entry");
        _active = true;
        CalendarService.Changed += OnCalendarChanged;
        _timer.Start();
        RefreshAsync().FireAndForget();
        AutomatonDebug.Log("CalendarViewModel.Activate: Exit");
    }

    public void Deactivate()
    {
        if (!_active)
        {
            return;
        }

        AutomatonDebug.Log("CalendarViewModel.Deactivate: Entry");
        _active = false;
        CalendarService.Changed -= OnCalendarChanged;
        _timer.Stop();
        AutomatonDebug.Log("CalendarViewModel.Deactivate: Exit");
    }

    public void Dispose()
    {
        Deactivate();
        AttachScheduler(null);
    }

    private void OnCalendarChanged()
    {
        Dispatcher.UIThread.Post(() => RefreshAsync().FireAndForget());
    }

    public void AttachScheduler(CalendarSchedulerService? scheduler)
    {
        AutomatonDebug.Log($"CalendarViewModel.AttachScheduler: Entry - hasScheduler={scheduler != null}");
        if (_scheduler != null)
        {
            _scheduler.TaskRunningChanged -= OnTaskRunningChanged;
            _scheduler.TaskStatusChanged -= OnTaskStatusChanged;
        }

        _scheduler = scheduler;
        if (_scheduler != null)
        {
            _scheduler.TaskRunningChanged += OnTaskRunningChanged;
            _scheduler.TaskStatusChanged += OnTaskStatusChanged;
        }

        OnPropertyChanged(nameof(SchedulerText));
        AutomatonDebug.Log("CalendarViewModel.AttachScheduler: Exit");
    }

    private void OnTaskRunningChanged(string id, bool running)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var row = Tasks.FirstOrDefault(t => t.Task.Id == id);
            if (row != null)
            {
                row.IsExecuting = running;
            }

            NotifySelection();
        });
    }

    private void OnTaskStatusChanged(string id, string status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var row = Tasks.FirstOrDefault(t => t.Task.Id == id);
            if (row != null)
            {
                row.ExecutionStatus = status;
            }
        });
    }

    public async Task InitializeForProjectAsync(string workingDirectory, string projectId, string projectName)
    {
        AutomatonDebug.Log($"CalendarViewModel.InitializeForProjectAsync: Entry - project={projectName}");
        await RefreshAsync();
        ThreadFilter = null;
        AutomatonDebug.Log("CalendarViewModel.InitializeForProjectAsync: Exit");
    }

    /// <summary>Clears filters so the task is visible, selects it, and optionally opens the editor.</summary>
    public async Task SelectTaskAsync(string taskId, bool edit = false)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        AutomatonDebug.Log($"CalendarViewModel.SelectTaskAsync: Entry - taskId={taskId}, edit={edit}");
        StatusFilter = "All";
        ThreadFilter = null;
        SearchText = string.Empty;
        MonthMode = false;
        await RefreshAsync();
        SelectedTask = Tasks.FirstOrDefault(t => t.Task.Id == taskId);
        if (SelectedTask == null)
        {
            AutomatonDebug.LogWarning($"CalendarViewModel.SelectTaskAsync: Exit - taskId={taskId} not in list");
            return;
        }

        if (edit)
        {
            EditTask();
        }

        AutomatonDebug.Log($"CalendarViewModel.SelectTaskAsync: Exit - taskId={taskId} selected");
    }

    /// <summary>The chat a new task targets by default: whichever chat was open when Calendar was opened.</summary>
    public void SetDefaultThread(string? stateId)
    {
        _defaultThread = stateId;
    }

    // ── Loading and filtering ─────────────────────────────────────────

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_refreshing)
        {
            _refreshAgain = true;
            return;
        }

        AutomatonDebug.Log("CalendarViewModel.RefreshAsync: Entry");
        _refreshing = true;
        IsLoading = true;
        try
        {
            do
            {
                _refreshAgain = false;
                _all = await _calendar.ListAllAsync();
                _targets = _all.ToDictionary(t => t.Id, ResolveTarget);
                var threads = await _calendar.ListThreadsAsync();
                if (!Threads.Select(t => t.StateId).SequenceEqual(threads.Select(t => t.StateId)))
                {
                    Threads = new(threads);
                    FilterThreads();
                }

                ApplyFilters();
                await LoadRunsAsync();
            }
            while (_refreshAgain);

            ErrorMessage = string.Empty;
            AutomatonDebug.Log($"CalendarViewModel.RefreshAsync: Exit - {_all.Count} tasks, {Tasks.Count} shown");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"CalendarViewModel.RefreshAsync: {ex.Message}");
            ErrorMessage = ex.Message;
        }
        finally
        {
            _refreshing = false;
            IsLoading = false;
            OnPropertyChanged(nameof(SchedulerText));
        }
    }

    private void ApplyFilters()
    {
        var source = _all.Where(MatchesStatusFilter);
        if (ThreadFilter != null)
        {
            source = source.Where(t => Target(t) == ThreadFilter.StateId);
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            source = source.Where(t => $"{t.Title} {t.Description} {ThreadLabel(t)}".Contains(SearchText, StringComparison.OrdinalIgnoreCase));
        }

        if (MonthMode)
        {
            source = source.Where(t => OccursOn(t, SelectedDate));
        }

        var sorted = source
            .OrderBy(SortRank)
            .ThenBy(t => SafeNext(t) ?? DateTime.MaxValue)
            .ToList();

        // Reconcile in place so selection and scroll position survive a refresh.
        var selectedId = SelectedTask?.Task.Id;
        foreach (var stale in Tasks.Where(r => sorted.All(t => t.Id != r.Task.Id)).ToList())
        {
            Tasks.Remove(stale);
        }

        for (var i = 0; i < sorted.Count; i++)
        {
            var task = sorted[i];
            var row = Tasks.FirstOrDefault(r => r.Task.Id == task.Id);
            if (row == null)
            {
                row = new CalendarTaskItemViewModel(task);
                Tasks.Insert(i, row);
            }
            else
            {
                row.Task = task;
                var current = Tasks.IndexOf(row);
                if (current != i)
                {
                    Tasks.Move(current, i);
                }
            }

            row.ThreadLabel = ThreadLabel(task);
            row.IsExecuting = _scheduler?.IsTaskRunning(task.Id) == true;
        }

        SelectedTask = Tasks.FirstOrDefault(t => t.Task.Id == selectedId);
        BuildMonth();
        NotifySelection();
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(SummaryText));
    }

    private bool MatchesStatusFilter(CalendarTask task)
    {
        return StatusFilter switch
        {
            "Active" => task.Status == CalendarTaskStatus.Pending,
            "Paused" => task.Status == CalendarTaskStatus.Paused,
            "Finished" => task.Status == CalendarTaskStatus.Completed,
            "Cancelled" => task.Status == CalendarTaskStatus.Cancelled,
            "Needs attention" => task.LastRunError != null,
            _ => true
        };
    }

    private int SortRank(CalendarTask task)
    {
        if (task.IsClaimed || _scheduler?.IsTaskRunning(task.Id) == true)
        {
            return 0;
        }

        return task.LastRunError != null ? 1 : 2;
    }

    private static DateTime? SafeNext(CalendarTask task)
    {
        try
        {
            return CalendarSchedule.NextRunUtc(task);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"CalendarViewModel.SafeNext: task {task.Id} has an invalid schedule: {ex.Message}");
            return null;
        }
    }

    private static bool OccursOn(CalendarTask task, DateTime date)
    {
        if (task.IsWatch || task.Recurrence is RecurrenceType.Minutely or RecurrenceType.Hourly)
        {
            return SafeNext(task)?.ToLocalTime().Date == date.Date;
        }

        if (task.TaskType == CalendarTaskType.Recurring)
        {
            return CalendarService.ComputeOccurrences(task, date.Date, date.Date).Count > 0;
        }

        return task.DueDate.Date == date.Date;
    }

    private void BuildMonth()
    {
        var start = new DateTime(SelectedDate.Year, SelectedDate.Month, 1);
        // Back up to the Monday on or before the first of the month.
        start = start.AddDays(-((int)start.DayOfWeek + 6) % 7);
        var days = Enumerable.Range(0, 42).Select(offset =>
        {
            var day = start.AddDays(offset);
            var count = _all.Count(t => t.Status == CalendarTaskStatus.Pending && OccursOn(t, day));
            return new CalendarDay(day, day.Day.ToString(CultureInfo.InvariantCulture), count == 0 ? string.Empty : $"{count} scheduled", day.Month == SelectedDate.Month);
        });
        MonthDays = new(days);
        OnPropertyChanged(nameof(MonthTitle));
    }

    private string? ResolveTarget(CalendarTask task)
    {
        return task.Schedule.TargetSessionId
            ?? _calendar.ResolveStateId(task.SourceSessionId)
            ?? task.TaskSessionId
            ?? task.WatchSessionId;
    }

    private string? Target(CalendarTask task)
    {
        return _targets.TryGetValue(task.Id, out var target) ? target : ResolveTarget(task);
    }

    private string ThreadLabel(CalendarTask task)
    {
        var target = Target(task);
        var known = Threads.FirstOrDefault(x => x.StateId == target);
        if (known != null)
        {
            return known.Label;
        }

        return target == null ? "Choose a chat" : "Previous execution chat";
    }

    partial void OnSearchTextChanged(string value)
    {
        ApplyFilters();
    }

    partial void OnStatusFilterChanged(string value)
    {
        ApplyFilters();
    }

    partial void OnThreadFilterChanged(CalendarThreadChoice? value)
    {
        ApplyFilters();
    }

    partial void OnMonthModeChanged(bool value)
    {
        ApplyFilters();
    }

    partial void OnSelectedDateChanged(DateTime value)
    {
        ApplyFilters();
    }

    partial void OnSelectedTaskChanged(CalendarTaskItemViewModel? value)
    {
        NotifySelection();
        LoadRunsAsync().FireAndForget();
    }

    partial void OnErrorMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasError));
    }

    partial void OnEditorErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasEditorError));
    }

    partial void OnThreadSearchChanged(string value)
    {
        FilterThreads();
    }

    private void NotifySelection()
    {
        foreach (var name in SelectionDerivedProperties)
        {
            OnPropertyChanged(name);
        }
    }

    private async Task LoadRunsAsync()
    {
        var id = SelectedTask?.Task.Id;
        try
        {
            var runs = id == null ? new List<CalendarRun>() : await _calendar.ListRunsAsync(id);
            if (SelectedTask?.Task.Id == id)
            {
                Runs = new(runs);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"CalendarViewModel.LoadRunsAsync: {ex.Message}");
            ErrorMessage = ex.Message;
        }

        OnPropertyChanged(nameof(HistoryEmpty));
    }

    private void FilterThreads()
    {
        FilteredThreads = new(Threads.Where(t => t.Label.Contains(ThreadSearch, StringComparison.OrdinalIgnoreCase)));
    }

    // ── Navigation commands ───────────────────────────────────────────

    [RelayCommand]
    private void ClearFilters()
    {
        ThreadFilter = null;
        SearchText = string.Empty;
        StatusFilter = "All";
    }

    [RelayCommand]
    private void SelectDay(CalendarDay day)
    {
        if (day == null)
        {
            return;
        }

        SelectedDate = day.Date;
    }

    [RelayCommand]
    private void PreviousMonth()
    {
        SelectedDate = SelectedDate.AddMonths(-1);
    }

    [RelayCommand]
    private void NextMonth()
    {
        SelectedDate = SelectedDate.AddMonths(1);
    }

    [RelayCommand]
    private void Today()
    {
        SelectedDate = DateTime.Today;
    }

    [RelayCommand]
    private void CloseDetails()
    {
        SelectedTask = null;
    }

    [RelayCommand]
    private void OpenChat()
    {
        if (SelectedTask == null)
        {
            return;
        }

        var target = Target(SelectedTask.Task);
        if (target == null)
        {
            AutomatonDebug.LogWarning($"CalendarViewModel.OpenChat: task {SelectedTask.Task.Id} has no target chat");
            return;
        }

        AutomatonDebug.Log($"CalendarViewModel.OpenChat: task {SelectedTask.Task.Id} -> {target}");
        OpenTaskSessionRequested?.Invoke(target);
    }

    [RelayCommand]
    private void OpenRunChat(CalendarRun run)
    {
        if (run?.SessionId == null)
        {
            return;
        }

        AutomatonDebug.Log($"CalendarViewModel.OpenRunChat: run {run.Id} -> {run.SessionId}");
        OpenTaskSessionRequested?.Invoke(run.SessionId);
    }

    // ── Schedule control commands ─────────────────────────────────────

    private async Task ActAsync(string name, Func<CalendarTask, Task> action)
    {
        if (SelectedTask == null)
        {
            return;
        }

        var task = SelectedTask.Task;
        AutomatonDebug.Log($"CalendarViewModel.{name}: Entry - taskId={task.Id}");
        try
        {
            await action(task);
            await RefreshAsync();
            AutomatonDebug.Log($"CalendarViewModel.{name}: Exit - taskId={task.Id}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"CalendarViewModel.{name}: taskId={task.Id} failed: {ex.Message}");
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private Task RunNowAsync()
    {
        return ActAsync(nameof(RunNowAsync), async t =>
        {
            if (_scheduler == null || !await _scheduler.RunNowAsync(t.Id))
            {
                throw new InvalidOperationException("Scheduler unavailable or the task is already running.");
            }
        });
    }

    [RelayCommand]
    private Task PauseAsync()
    {
        return ActAsync(nameof(PauseAsync), async t =>
        {
            if (t.Status == CalendarTaskStatus.Paused)
            {
                await _calendar.ResumeAsync(t.Id);
                return;
            }

            await _calendar.SetStatusAsync(t.Id, CalendarTaskStatus.Paused);
        });
    }

    [RelayCommand]
    private Task SkipNextAsync()
    {
        return ActAsync(nameof(SkipNextAsync), t => _calendar.SkipNextAsync(t.Id));
    }

    [RelayCommand]
    private Task CancelScheduleAsync()
    {
        return ActAsync(nameof(CancelScheduleAsync), t => _calendar.SetStatusAsync(t.Id, CalendarTaskStatus.Cancelled));
    }

    /// <summary>How long a first click on Delete waits for the second before it resets.</summary>
    private static readonly TimeSpan DeleteConfirmWindow = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Deletes a task from its row in the list, on the second click: the first turns the button
    /// into "Really delete?" for a few seconds, because a delete cannot be undone. Its run history
    /// goes with it (foreign key cascade).
    /// </summary>
    [RelayCommand]
    private async Task DeleteTaskAsync(CalendarTaskItemViewModel? item)
    {
        if (item == null)
        {
            return;
        }

        var taskId = item.Task.Id;
        if (!item.IsConfirmingDelete)
        {
            item.IsConfirmingDelete = true;
            AutomatonDebug.Log($"CalendarViewModel.DeleteTaskAsync: waiting for confirmation - taskId={taskId}");
            DispatcherTimer.RunOnce(() =>
            {
                if (item.IsConfirmingDelete)
                {
                    item.IsConfirmingDelete = false;
                    AutomatonDebug.Log($"CalendarViewModel.DeleteTaskAsync: confirmation lapsed - taskId={taskId}");
                }
            }, DeleteConfirmWindow);
            return;
        }

        item.IsConfirmingDelete = false;
        AutomatonDebug.Log($"CalendarViewModel.DeleteTaskAsync: Entry - deleting taskId={taskId}, title={item.Task.Title}, busy={item.IsBusy}");
        try
        {
            if (SelectedTask?.Task.Id == taskId)
            {
                SelectedTask = null;
            }

            await _calendar.DeleteTaskAsync(taskId);
            await RefreshAsync();
            AutomatonDebug.Log($"CalendarViewModel.DeleteTaskAsync: Exit - deleted {taskId}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"CalendarViewModel.DeleteTaskAsync: could not delete {taskId}: {ex.Message}");
            ErrorMessage = $"Could not delete the task: {ex.Message}";
        }
    }

    [RelayCommand]
    private void StopRun()
    {
        if (SelectedTask == null)
        {
            return;
        }

        _scheduler?.StopRun(SelectedTask.Task.Id);
    }

    [RelayCommand]
    private void RescheduleNext()
    {
        NextDate = DateTimeOffset.Now;
        NextTime = DateTime.Now.AddHours(1).TimeOfDay;
        ShowNextEditor = true;
    }

    [RelayCommand]
    private void CloseNextEditor()
    {
        ShowNextEditor = false;
    }

    [RelayCommand]
    private Task SaveNextAsync()
    {
        return ActAsync(nameof(SaveNextAsync), async t =>
        {
            if (!NextDate.HasValue || !NextTime.HasValue)
            {
                throw new ArgumentException("Choose a date and time.");
            }

            var utc = CalendarSchedule.ToUtc(NextDate.Value.Date.Add(NextTime.Value), t.Schedule.TimeZoneId);
            if (utc <= DateTime.UtcNow)
            {
                throw new ArgumentException("Choose a future time.");
            }

            await _calendar.SetNextAsync(t.Id, utc);
            ShowNextEditor = false;
        });
    }

    // ── Editor ────────────────────────────────────────────────────────

    [RelayCommand]
    private void AddTask()
    {
        _editing = null;
        LoadEditor(new CalendarTask { Schedule = new() { TargetSessionId = _defaultThread } });
    }

    [RelayCommand]
    private void EditTask()
    {
        if (SelectedTask == null)
        {
            return;
        }

        _editing = SelectedTask.Task;
        LoadEditor(_editing);
    }

    private void LoadEditor(CalendarTask task)
    {
        AutomatonDebug.Log($"CalendarViewModel.LoadEditor: Entry - taskId={task.Id}, editing={_editing != null}");
        EditorTitle = task.Title;
        EditorDescription = task.IsWatch ? task.Objective ?? string.Empty : task.Description ?? string.Empty;
        EditorThread = Threads.FirstOrDefault(x => x.StateId == Target(task));
        ThreadSearch = string.Empty;
        EditorDueDate = new DateTimeOffset(task.DueDate);
        EditorDueTime = TimeSpan.TryParse(task.DueTime, CultureInfo.InvariantCulture, out var time) ? time : DateTime.Now.AddHours(1).TimeOfDay;
        EditorKind = task.IsWatch ? KindCheck : task.TaskType == CalendarTaskType.Recurring ? KindRepeating : KindOnce;
        EditorRecurrence = (task.Recurrence ?? RecurrenceType.Daily).ToString();
        EditorInterval = task.IsWatch ? task.IntervalMinutes ?? 60 : task.RecurrenceInterval;
        EditorTimeZone = task.Schedule.TimeZoneId;
        EditorWeekdays = task.Schedule.WeekdaysOnly;
        EditorRunWithoutAsking = task.RunWithoutAsking;
        EditorEndMode = task.EndAfter.HasValue ? EndAfterRuns : task.EndDate.HasValue ? EndOnDate : EndNever;
        EditorEndCount = task.EndAfter ?? 10;
        EditorEndDate = task.EndDate.HasValue ? new DateTimeOffset(task.EndDate.Value) : null;
        EditorStopCondition = task.StopCondition ?? string.Empty;
        EditorNotifyCriteria = task.NotifyCriteria ?? string.Empty;
        EditorBaseline = task.LastObservation ?? string.Empty;
        EditorNotify = task.Schedule.NotificationPolicy switch
        {
            "all" => NotifyAll,
            "failures" => NotifyFailures,
            "custom" => NotifyCustom,
            _ => NotifyChanges
        };
        EditorMissed = task.Schedule.MissedRunPolicy == "skip" ? MissedSkip : MissedRunOnce;
        EditorError = string.Empty;
        ShowTaskEditor = true;
        OnPropertyChanged(nameof(EditorHeading));
        UpdatePreview();
        AutomatonDebug.Log("CalendarViewModel.LoadEditor: Exit");
    }

    /// <summary>Builds the task the editor currently describes, starting from a copy of the task being edited.</summary>
    private CalendarTask EditorTask()
    {
        var task = _editing == null
            ? new CalendarTask()
            : JsonSerializer.Deserialize<CalendarTask>(JsonSerializer.Serialize(_editing)) ?? new CalendarTask();

        task.Title = EditorTitle.Trim();
        task.Description = EditorDescription.Trim();
        task.IsWatch = IsCheck;
        task.Objective = IsCheck ? EditorDescription.Trim() : null;
        task.TaskType = EditorKind == KindOnce ? CalendarTaskType.OneOff : CalendarTaskType.Recurring;
        task.DueDate = EditorDueDate?.Date ?? DateTime.Today;
        task.DueTime = EditorDueTime?.ToString(@"hh\:mm");
        task.Recurrence = IsRepeating ? Enum.Parse<RecurrenceType>(EditorRecurrence) : null;
        task.RecurrenceInterval = EditorInterval;
        task.IntervalMinutes = IsCheck ? EditorInterval : null;
        task.EndAfter = EndByCount ? EditorEndCount : null;
        task.EndDate = EndByDate ? EditorEndDate?.Date : null;
        task.Schedule.TargetSessionId = EditorThread?.StateId;
        task.Schedule.TimeZoneId = EditorTimeZone;
        task.Schedule.WeekdaysOnly = CanUseWeekdays && EditorWeekdays;
        task.RunWithoutAsking = EditorRunWithoutAsking;
        task.Schedule.NotificationPolicy = EditorNotify switch
        {
            NotifyAll => "all",
            NotifyFailures => "failures",
            NotifyCustom => "custom",
            _ => "changes"
        };
        task.Schedule.MissedRunPolicy = EditorMissed == MissedSkip ? "skip" : "run_once";
        task.StopCondition = string.IsNullOrWhiteSpace(EditorStopCondition) ? null : EditorStopCondition.Trim();
        task.NotifyCriteria = EditorNotifyCriteria;
        task.LastObservation = EditorBaseline;
        return task;
    }

    private void UpdatePreview()
    {
        foreach (var name in EditorDerivedProperties)
        {
            OnPropertyChanged(name);
        }

        try
        {
            var task = EditorTask();
            CalendarSchedule.Validate(task);
            var initial = CalendarSchedule.InitialNextRunUtc(task, DateTime.UtcNow);
            if (initial == null)
            {
                PreviewText = CalendarSchedule.Describe(task) + "\nNo runs remain for this schedule.";
                return;
            }

            var next = initial.Value;
            var zone = TimeZoneInfo.FindSystemTimeZoneById(task.Schedule.TimeZoneId);
            var times = new List<string>();
            var limit = Math.Min(3, task.EndAfter ?? 3);
            for (var i = 0; i < limit; i++)
            {
                if (!CalendarSchedule.WithinEnd(task, next))
                {
                    break;
                }

                times.Add(TimeZoneInfo.ConvertTimeFromUtc(next, zone).ToString("ddd dd MMM HH:mm"));
                var following = CalendarSchedule.NextAfter(task, next);
                if (following == null)
                {
                    break;
                }

                next = following.Value;
            }

            PreviewText = CalendarSchedule.Describe(task) + "\nNext runs: " + string.Join(" · ", times);
        }
        catch (Exception ex)
        {
            PreviewText = ex.Message;
        }
    }

    [RelayCommand]
    private void CloseEditor()
    {
        ShowTaskEditor = false;
    }

    [RelayCommand]
    private async Task SaveTaskAsync()
    {
        AutomatonDebug.Log($"CalendarViewModel.SaveTaskAsync: Entry - editing={_editing?.Id}");
        IsSaving = true;
        EditorError = string.Empty;
        try
        {
            if (EditorThread == null)
            {
                throw new ArgumentException("Choose the chat where the assistant should run.");
            }

            if (!IsCheck && (!EditorDueDate.HasValue || !EditorDueTime.HasValue))
            {
                throw new ArgumentException("Choose a start date and time.");
            }

            if (EndByDate && !EditorEndDate.HasValue)
            {
                throw new ArgumentException("Choose an end date.");
            }

            var task = EditorTask();
            CalendarSchedule.Validate(task);
            if (_editing == null)
            {
                task.SourceSessionId = task.Schedule.TargetSessionId;
                task.NextRunAt = CalendarSchedule.InitialNextRunUtc(task, DateTime.UtcNow);
                await _calendar.CreateTaskAsync(task);
            }
            else
            {
                await _calendar.SaveDefinitionAsync(task);
            }

            ShowTaskEditor = false;
            await RefreshAsync();
            SelectedTask = Tasks.FirstOrDefault(t => t.Task.Id == task.Id);
            AutomatonDebug.Log($"CalendarViewModel.SaveTaskAsync: Exit - taskId={task.Id} nextRunAt={task.NextRunAt:O}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"CalendarViewModel.SaveTaskAsync: rejected: {ex.Message}");
            EditorError = ex.Message;
        }
        finally
        {
            IsSaving = false;
        }
    }
}
