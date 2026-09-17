using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services;
using Automaton.Core.Services.Goals;
using Automaton.Tools.Models;
using Automaton.Tools.Tools;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

public partial class GoalsViewModel : ViewModelBase
{
    private GoalStore? _goalStore;
    private string? _workingDirectory;
    private string? _projectId;

    /// <summary>
    /// Event raised when goals are changed (add, update, delete, move).
    /// Used to broadcast goal changes to remote devices via protocol.
    /// </summary>
    public event EventHandler<GoalChangedEventArgs>? GoalsChanged;

    [ObservableProperty]
    private ObservableCollection<ProjectGoal> _activeGoals = new();

    [ObservableProperty]
    private ObservableCollection<ProjectGoal> _backlogGoals = new();

    [ObservableProperty]
    private ObservableCollection<ProjectGoal> _blockedGoals = new();

    [ObservableProperty]
    private ObservableCollection<ProjectGoal> _completedGoals = new();

    [ObservableProperty]
    private int _totalGoals;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private ProjectGoal? _selectedGoal;

    // Dialog state for embedded dialogs (mobile-friendly, no separate windows)
    [ObservableProperty]
    private bool _showGoalEditor;

    [ObservableProperty]
    private bool _showDeleteConfirm;

    [ObservableProperty]
    private ProjectGoal? _editingGoal;

    [ObservableProperty]
    private ProjectGoal? _deletingGoal;

    // ── Goal tracking (GOALSUPDATE.md §5.6, §9) ──

    /// <summary>Goals the model has finished and handed over for the human's one review.</summary>
    [ObservableProperty]
    private ObservableCollection<ProjectGoal> _reviewGoals = new();

    /// <summary>Goals where a model has proposed a change to a criterion the human wrote.</summary>
    [ObservableProperty]
    private ObservableCollection<ProjectGoal> _scopeGoals = new();

    [ObservableProperty]
    private bool _hasAttentionItems;

    [ObservableProperty]
    private bool _showReviewSheet;

    [ObservableProperty]
    private ProjectGoal? _reviewingGoal;

    [ObservableProperty]
    private string _reviewComment = string.Empty;

    /// <summary>True while a check command is running from the review sheet.</summary>
    [ObservableProperty]
    private bool _isRunningCheck;

    /// <summary>What the last check run from the review sheet found.</summary>
    [ObservableProperty]
    private string _checkResultText = string.Empty;

    [ObservableProperty]
    private bool _showGateDialog;

    [ObservableProperty]
    private ProjectGoal? _gateGoal;

    [ObservableProperty]
    private ObservableCollection<string> _gateOutstanding = new();

    [ObservableProperty]
    private bool _showScopeDialog;

    [ObservableProperty]
    private ProjectGoal? _scopeGoal;

    [ObservableProperty]
    private ObservableCollection<ScopeChangeItem> _scopeChanges = new();

    private GoalTrackingService? _goalService;
    private int _refreshQueued;

    /// <summary>
    /// Gets or sets the project ID this GoalsViewModel is associated with.
    /// Null means workspace-level goals.
    /// </summary>
    public string? ProjectId
    {
        get => _projectId;
        set
        {
            if (SetProperty(ref _projectId, value))
            {
                // Reload goals when project changes
                if (_workingDirectory != null)
                {
                    _ = LoadGoalsAsync();
                }
            }
        }
    }

    /// <summary>
    /// Gets the project name if this is a project-specific view
    /// </summary>
    public string? ProjectName { get; private set; }

    public ICommand RefreshCommand { get; }
    public ICommand MoveToActiveCommand { get; }
    public ICommand MoveToBlockedCommand { get; }
    public ICommand MoveToCompletedCommand { get; }
    public ICommand ShowGoalDetailsCommand { get; }
    public ICommand NewGoalCommand { get; }
    public ICommand DeleteGoalCommand { get; }
    public ICommand EditGoalCommand { get; }
    public ICommand SaveGoalCommand { get; }
    public ICommand CancelGoalEditCommand { get; }
    public ICommand ConfirmDeleteCommand { get; }
    public ICommand CancelDeleteCommand { get; }
    public ICommand DismissErrorCommand { get; }
    public ICommand OpenReviewCommand { get; }
    public ICommand AcceptReviewCommand { get; }
    public ICommand SendBackReviewCommand { get; }
    public ICommand CloseReviewCommand { get; }
    public ICommand RunCheckCommand { get; }
    public ICommand CompleteAnywayCommand { get; }
    public ICommand CancelGateCommand { get; }
    public ICommand OpenScopeCommand { get; }
    public ICommand ApproveScopeCommand { get; }
    public ICommand RejectScopeCommand { get; }
    public ICommand CloseScopeCommand { get; }

    public GoalsViewModel()
    {
        DismissErrorCommand = new RelayCommand(DismissError);
        OpenReviewCommand = new RelayCommand<ProjectGoal>(OpenReview);
        AcceptReviewCommand = new AsyncRelayCommand(AcceptReviewAsync);
        SendBackReviewCommand = new AsyncRelayCommand(SendBackReviewAsync);
        CloseReviewCommand = new RelayCommand(CloseReview);
        RunCheckCommand = new AsyncRelayCommand<GoalCriterion>(RunCheckAsync);
        CompleteAnywayCommand = new AsyncRelayCommand(CompleteAnywayAsync);
        CancelGateCommand = new RelayCommand(CancelGate);
        OpenScopeCommand = new RelayCommand<ProjectGoal>(OpenScope);
        ApproveScopeCommand = new AsyncRelayCommand<ScopeChangeItem>(item => DecideScopeAsync(item, approve: true));
        RejectScopeCommand = new AsyncRelayCommand<ScopeChangeItem>(item => DecideScopeAsync(item, approve: false));
        CloseScopeCommand = new RelayCommand(CloseScope);
        InitializeTrackingCommands();
        GoalTrackingService.GoalChanged += OnTrackedGoalChanged;

        RefreshCommand = new AsyncRelayCommand(LoadGoalsAsync);
        MoveToActiveCommand = new AsyncRelayCommand<ProjectGoal>(MoveToActiveAsync);
        MoveToBlockedCommand = new AsyncRelayCommand<ProjectGoal>(MoveToBlockedAsync);
        MoveToCompletedCommand = new AsyncRelayCommand<ProjectGoal>(MoveToCompletedAsync);
        ShowGoalDetailsCommand = new RelayCommand<ProjectGoal>(ShowGoalDetails);
        NewGoalCommand = new RelayCommand(OnNewGoal);
        DeleteGoalCommand = new RelayCommand<ProjectGoal>(OnDeleteGoal);
        EditGoalCommand = new RelayCommand<ProjectGoal>(OnEditGoal);
        SaveGoalCommand = new AsyncRelayCommand(SaveGoalAsync);
        CancelGoalEditCommand = new RelayCommand(CancelGoalEdit);
        ConfirmDeleteCommand = new AsyncRelayCommand(ConfirmDeleteAsync);
        CancelDeleteCommand = new RelayCommand(CancelDelete);
    }

    /// <summary>
    /// Initialize for project-specific goals
    /// </summary>
    public async Task InitializeForProjectAsync(string workingDirectory, string projectId, string projectName)
    {
        _workingDirectory = workingDirectory;
        _projectId = projectId;
        ProjectName = projectName;

        if (string.IsNullOrWhiteSpace(projectId))
        {
            // Goals belong to a project; the workspace-level entry has none to show.
            AutomatonDebug.LogWarning("GoalsViewModel.InitializeForProjectAsync: Exit - no project selected");
            _goalStore = null;
            ActiveGoals.Clear();
            BacklogGoals.Clear();
            BlockedGoals.Clear();
            CompletedGoals.Clear();
            ReviewGoals.Clear();
            ScopeGoals.Clear();
            HasAttentionItems = false;
            TotalGoals = 0;
            ShowError("Select a project to see its goals.");
            return;
        }

        _goalService = await Task.Run(() => new GoalTrackingService());
        _goalStore = new GoalStore(projectId, GoalCaller.ForHuman(projectId), _goalService);
        await LoadGoalsAsync();
    }

    /// <summary>
    /// A goal changed somewhere - a model recording progress, another device, another view.
    /// Reloads on the UI thread, coalescing a burst of changes into one reload.
    /// </summary>
    private void OnTrackedGoalChanged(string goalId)
    {
        if (_goalStore == null)
        {
            return;
        }

        if (System.Threading.Interlocked.Exchange(ref _refreshQueued, 1) == 1)
        {
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(400);
                System.Threading.Interlocked.Exchange(ref _refreshQueued, 0);

                // An open dialog is showing a goal as it was loaded; do not pull it from under the human.
                if (ShowGoalEditor || ShowReviewSheet || ShowGateDialog || ShowScopeDialog || ShowDeleteConfirm || IsLoading)
                {
                    return;
                }

                // The tracking panel shows live state: a model recording progress should be
                // seen as it happens, unless a check is running from the panel itself.
                if (ShowTrackingPanel)
                {
                    if (!IsRunningCheck)
                    {
                        await ReloadTrackingAsync();
                    }

                    return;
                }

                await LoadGoalsAsync(keepError: true);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"GoalsViewModel.OnTrackedGoalChanged: refresh failed - {ex.Message}");
            }
        });
    }

    private Task LoadGoalsAsync()
    {
        return LoadGoalsAsync(keepError: false);
    }

    private async Task LoadGoalsAsync(bool keepError)
    {
        if (_goalStore == null)
        {
            // Design-time or not initialized
            LoadDesignTimeData();
            return;
        }

        IsLoading = true;
        if (!keepError)
        {
            HasError = false;
            ErrorMessage = string.Empty;
        }

        try
        {
            var goals = await _goalStore.LoadGoalsAsync();

            ActiveGoals.Clear();
            BacklogGoals.Clear();
            BlockedGoals.Clear();
            CompletedGoals.Clear();
            ReviewGoals.Clear();
            ScopeGoals.Clear();

            foreach (var goal in goals.OrderByDescending(g => g.UpdatedAt))
            {
                switch (goal.Status)
                {
                    case GoalStatus.Backlog:
                        BacklogGoals.Add(goal);
                        break;
                    case GoalStatus.Active:
                        ActiveGoals.Add(goal);
                        break;
                    case GoalStatus.Blocked:
                        BlockedGoals.Add(goal);
                        break;
                    case GoalStatus.Completed:
                        CompletedGoals.Add(goal);
                        break;
                    case GoalStatus.AwaitingReview:
                        // Finished by the model and waiting for the one review: shown in the
                        // attention strip, not in a column, because there is no work left on it.
                        ReviewGoals.Add(goal);
                        break;
                    case GoalStatus.Cancelled:
                        // Don't show cancelled goals on the board
                        break;
                }

                if (goal.HasPendingScopeChanges)
                {
                    ScopeGoals.Add(goal);
                }
            }

            HasAttentionItems = ReviewGoals.Count > 0 || ScopeGoals.Count > 0;
            TotalGoals = goals.Count;
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorMessage = $"Failed to load goals: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task MoveToActiveAsync(ProjectGoal? goal)
    {
        if (goal == null || _goalStore == null) return;
        await UpdateGoalStatusAsync(goal, GoalStatus.Active);
    }

    private async Task MoveToBlockedAsync(ProjectGoal? goal)
    {
        if (goal == null || _goalStore == null) return;
        await UpdateGoalStatusAsync(goal, GoalStatus.Blocked);
    }

    private async Task MoveToCompletedAsync(ProjectGoal? goal)
    {
        if (goal == null || _goalStore == null) return;
        await UpdateGoalStatusAsync(goal, GoalStatus.Completed);
    }

    public async Task MoveGoalToColumnAsync(ProjectGoal goal, string sourceColumn, string targetColumn)
    {
        if (goal == null || string.IsNullOrEmpty(targetColumn)) return;

        // Determine new status based on target column
        GoalStatus newStatus = targetColumn switch
        {
            "Backlog" => GoalStatus.Backlog,
            "Active" => GoalStatus.Active,
            "Blocked" => GoalStatus.Blocked,
            "Completed" => GoalStatus.Completed,
            _ => goal.Status
        };

        // Only update if status changed
        if (goal.Status != newStatus)
        {
            await UpdateGoalStatusAsync(goal, newStatus);
        }
    }

    private async Task UpdateGoalStatusAsync(ProjectGoal goal, GoalStatus newStatus)
    {
        if (_goalStore == null) return;

        try
        {
            var goals = await _goalStore.LoadGoalsAsync();
            var existingGoal = goals.FirstOrDefault(g => g.Id == goal.Id);

            if (existingGoal != null)
            {
                existingGoal.Status = newStatus;
                existingGoal.UpdatedAt = DateTime.UtcNow;
                await _goalStore.SaveGoalsAsync(goals);

                // Refresh the collections
                await LoadGoalsAsync();

                // Notify listeners that goals changed (move is a type of update)
                GoalsChanged?.Invoke(this, new GoalChangedEventArgs(_projectId ?? string.Empty, GoalChangeType.Move, existingGoal));
            }
        }
        catch (GoalGateRefusedException refused)
        {
            // Not an error: the goal is not finished. Say what is left and offer the override.
            AutomatonDebug.Log($"GoalsViewModel.UpdateGoalStatusAsync: gate refused completion of {goal.Id} - {refused.Outstanding.Count} outstanding");
            await LoadGoalsAsync();
            GateGoal = goal;
            GateOutstanding = new ObservableCollection<string>(refused.Outstanding);
            ShowGateDialog = true;
        }
        catch (Exception ex)
        {
            await LoadGoalsAsync();
            ShowError($"Could not change the goal's status: {ex.Message}");
        }
    }

    private void ShowError(string message)
    {
        AutomatonDebug.LogWarning($"GoalsViewModel.ShowError: {message}");
        ErrorMessage = message;
        HasError = true;
    }

    private void DismissError()
    {
        HasError = false;
        ErrorMessage = string.Empty;
    }

    // ── Completing over the gate ──────────────────────────────────────────

    private async Task CompleteAnywayAsync()
    {
        var goal = GateGoal;
        if (goal == null || _goalService == null || string.IsNullOrWhiteSpace(_projectId))
        {
            CancelGate();
            return;
        }

        try
        {
            var service = _goalService;
            var projectId = _projectId;
            await Task.Run(() => service.RequestCompletion(GoalCaller.ForHuman(projectId), goal.Id, null, overrideGate: true));
            AutomatonDebug.Log($"GoalsViewModel.CompleteAnywayAsync: {goal.Id} completed over the gate by the human");
            GoalsChanged?.Invoke(this, new GoalChangedEventArgs(projectId, GoalChangeType.Move, goal));
        }
        catch (Exception ex)
        {
            ShowError($"Could not complete the goal: {ex.Message}");
        }
        finally
        {
            CancelGate();
            await LoadGoalsAsync(keepError: true);
        }
    }

    private void CancelGate()
    {
        ShowGateDialog = false;
        GateGoal = null;
        GateOutstanding = new ObservableCollection<string>();
    }

    // ── The one review ────────────────────────────────────────────────────

    private void OpenReview(ProjectGoal? goal)
    {
        if (goal == null)
        {
            return;
        }

        ReviewingGoal = goal;
        ReviewComment = string.Empty;
        ShowReviewSheet = true;
    }

    private void CloseReview()
    {
        ShowReviewSheet = false;
        ReviewingGoal = null;
        ReviewComment = string.Empty;
        CheckResultText = string.Empty;
    }

    /// <summary>
    /// Runs one criterion's check command from the review sheet. Pressing the button is the
    /// human's approval, so no permission prompt follows it.
    /// </summary>
    private async Task RunCheckAsync(GoalCriterion? criterion)
    {
        var goal = ReviewingGoal;
        if (criterion == null || goal == null || _goalService == null || _goalStore == null || string.IsNullOrWhiteSpace(_projectId))
        {
            return;
        }

        if (IsRunningCheck)
        {
            return;
        }

        IsRunningCheck = true;
        CheckResultText = $"Running the check for {criterion.ShortId}: {criterion.CheckCommand}";
        AutomatonDebug.Log($"GoalsViewModel.RunCheckAsync: Entry - goal={goal.Id}, criterion={criterion.ShortId}");

        try
        {
            var service = _goalService;
            var projectId = _projectId;
            var outcomes = await Task.Run(() => service.RunChecksAsync(GoalCaller.ForHuman(projectId), goal.Id, criterion.ShortId, new ShellGoalCheckRunner(), approve: null));
            var outcome = outcomes.FirstOrDefault();
            CheckResultText = outcome == null
                ? "The check did not run."
                : $"{outcome.ShortId}: {outcome.Result}{(outcome.ExitCode.HasValue ? $" (exit {outcome.ExitCode})" : string.Empty)} in {outcome.Duration.TotalSeconds:0.0}s{(string.IsNullOrWhiteSpace(outcome.Explanation) ? string.Empty : $" - {outcome.Explanation}")}";
            AutomatonDebug.Log($"GoalsViewModel.RunCheckAsync: {CheckResultText}");

            // Show what is stored now. A check that fails reopens the goal, and then there is
            // nothing left to review.
            var refreshed = (await _goalStore.LoadGoalsAsync()).FirstOrDefault(candidate => candidate.Id == goal.Id);
            if (refreshed == null || !refreshed.IsAwaitingReview)
            {
                var message = CheckResultText;
                CloseReview();
                await LoadGoalsAsync(keepError: true);
                ShowError($"{message} The goal is no longer waiting for review.");
                return;
            }

            ReviewingGoal = refreshed;
        }
        catch (Exception ex)
        {
            CheckResultText = $"The check could not be run: {ex.Message}";
            AutomatonDebug.LogError($"GoalsViewModel.RunCheckAsync: {ex.Message}");
        }
        finally
        {
            IsRunningCheck = false;
        }
    }

    private async Task AcceptReviewAsync()
    {
        var goal = ReviewingGoal;
        if (goal == null || _goalService == null || string.IsNullOrWhiteSpace(_projectId))
        {
            CloseReview();
            return;
        }

        try
        {
            var service = _goalService;
            var projectId = _projectId;
            await Task.Run(() => service.AcceptReview(GoalCaller.ForHuman(projectId), goal.Id));
            AutomatonDebug.Log($"GoalsViewModel.AcceptReviewAsync: {goal.Id} accepted");
            GoalsChanged?.Invoke(this, new GoalChangedEventArgs(projectId, GoalChangeType.Move, goal));
        }
        catch (Exception ex)
        {
            ShowError($"Could not accept the goal: {ex.Message}");
        }
        finally
        {
            CloseReview();
            await LoadGoalsAsync(keepError: true);
        }
    }

    private async Task SendBackReviewAsync()
    {
        var goal = ReviewingGoal;
        if (goal == null || _goalService == null || string.IsNullOrWhiteSpace(_projectId))
        {
            CloseReview();
            return;
        }

        if (string.IsNullOrWhiteSpace(ReviewComment))
        {
            ShowError("Say what needs to change before sending a goal back.");
            return;
        }

        try
        {
            var service = _goalService;
            var projectId = _projectId;
            var comment = ReviewComment;
            await Task.Run(() => service.SendBackReview(GoalCaller.ForHuman(projectId), goal.Id, comment));
            AutomatonDebug.Log($"GoalsViewModel.SendBackReviewAsync: {goal.Id} sent back");
            GoalsChanged?.Invoke(this, new GoalChangedEventArgs(projectId, GoalChangeType.Move, goal));
        }
        catch (Exception ex)
        {
            ShowError($"Could not send the goal back: {ex.Message}");
        }
        finally
        {
            CloseReview();
            await LoadGoalsAsync(keepError: true);
        }
    }

    // ── Changes a model proposed to the human's criteria ──────────────────

    private void OpenScope(ProjectGoal? goal)
    {
        if (goal == null)
        {
            return;
        }

        ScopeGoal = goal;
        ScopeChanges = new ObservableCollection<ScopeChangeItem>(goal.PendingScopeChanges.Select(change => new ScopeChangeItem(change.Id, change.Describe())));
        ShowScopeDialog = true;
    }

    private void CloseScope()
    {
        ShowScopeDialog = false;
        ScopeGoal = null;
        ScopeChanges = new ObservableCollection<ScopeChangeItem>();
    }

    private async Task DecideScopeAsync(ScopeChangeItem? item, bool approve)
    {
        var goal = ScopeGoal;
        if (item == null || goal == null || _goalService == null || string.IsNullOrWhiteSpace(_projectId))
        {
            return;
        }

        try
        {
            var service = _goalService;
            var projectId = _projectId;
            await Task.Run(() =>
            {
                if (approve)
                {
                    service.ApproveScopeChange(GoalCaller.ForHuman(projectId), goal.Id, item.Id);
                    return;
                }

                service.RejectScopeChange(GoalCaller.ForHuman(projectId), goal.Id, item.Id);
            });

            AutomatonDebug.Log($"GoalsViewModel.DecideScopeAsync: change {item.Id} on {goal.Id} {(approve ? "approved" : "rejected")}");
            ScopeChanges.Remove(item);
            GoalsChanged?.Invoke(this, new GoalChangedEventArgs(projectId, GoalChangeType.Update, goal));
        }
        catch (Exception ex)
        {
            ShowError($"Could not record the decision: {ex.Message}");
        }

        if (ScopeChanges.Count > 0)
        {
            return;
        }

        CloseScope();
        await LoadGoalsAsync(keepError: true);
    }

    private void ShowGoalDetails(ProjectGoal? goal)
    {
        if (goal == null) return;
        SelectedGoal = goal;
        // TODO: Open a dialog or expand the card to show full details
        // For now, we can trigger an event or use a dialog service
    }

    private void LoadDesignTimeData()
    {
        // Sample data for design-time
        ActiveGoals.Add(new ProjectGoal
        {
            Id = Guid.NewGuid().ToString(),
            Description = "Implement Kanban Board for Goals",
            WorkingFolder = "C:\\Users\\YourName\\dev\\automaton",
            Status = GoalStatus.Active,
            SuccessCriteria = new() { "Create UI", "Create ViewModel", "Add navigation" },
            Milestones = new() 
            { 
                new GoalMilestone 
                { 
                    Id = "M1", 
                    Description = "Create Views",
                    Criteria = new() { "GoalsView.axaml", "GoalsView.axaml.cs" }
                } 
            },
            Plan = new() { "Create XAML layout", "Create ViewModel", "Add to menu" },
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            UpdatedAt = DateTime.UtcNow
        });

        BlockedGoals.Add(new ProjectGoal
        {
            Id = Guid.NewGuid().ToString(),
            Description = "Add Drag and Drop Support",
            WorkingFolder = "C:\\Users\\YourName\\dev\\automaton",
            Status = GoalStatus.Blocked,
            SuccessCriteria = new() { "Drag cards between columns" },
            CreatedAt = DateTime.UtcNow.AddDays(-5),
            UpdatedAt = DateTime.UtcNow.AddDays(-1)
        });

        CompletedGoals.Add(new ProjectGoal
        {
            Id = Guid.NewGuid().ToString(),
            Description = "Set up Project Structure",
            WorkingFolder = "C:\\Users\\YourName\\dev\\automaton",
            Status = GoalStatus.Completed,
            SuccessCriteria = new() { "Create folders", "Set up solution" },
            CreatedAt = DateTime.UtcNow.AddDays(-10),
            UpdatedAt = DateTime.UtcNow.AddDays(-3)
        });

        TotalGoals = 3;
    }

    /// <summary>
    /// Opens the new goal editor dialog
    /// </summary>
    private void OnNewGoal()
    {
        EditingGoal = new ProjectGoal
        {
            Status = GoalStatus.Backlog,
            WorkingFolder = _workingDirectory ?? string.Empty
        };
        ShowGoalEditor = true;
    }

    /// <summary>
    /// Opens the edit goal dialog for the specified goal
    /// </summary>
    private void OnEditGoal(ProjectGoal? goal)
    {
        if (goal == null) return;
        
        // Create a copy for editing
        EditingGoal = new ProjectGoal
        {
            Id = goal.Id,
            Description = goal.Description,
            WorkingFolder = goal.WorkingFolder,
            Status = goal.Status,
            SuccessCriteria = new(goal.SuccessCriteria),
            Milestones = new(goal.Milestones),
            Plan = new(goal.Plan),
            DownloadedDocs = goal.DownloadedDocs,
            ProjectId = goal.ProjectId,
            CreatedAt = goal.CreatedAt,
            UpdatedAt = goal.UpdatedAt
        };
        ShowGoalEditor = true;
    }

    /// <summary>
    /// Shows the delete confirmation dialog for the specified goal
    /// </summary>
    private void OnDeleteGoal(ProjectGoal? goal)
    {
        if (goal == null) return;
        DeletingGoal = goal;
        ShowDeleteConfirm = true;
    }

    /// <summary>
    /// Confirms and executes the delete operation
    /// </summary>
    private async Task ConfirmDeleteAsync()
    {
        if (DeletingGoal == null || _goalStore == null)
        {
            CancelDelete();
            return;
        }

        var deletedGoal = DeletingGoal;
        try
        {
            var goals = await _goalStore.LoadGoalsAsync();
            var existingGoal = goals.FirstOrDefault(g => g.Id == DeletingGoal.Id);

            if (existingGoal != null)
            {
                goals.Remove(existingGoal);
                await _goalStore.SaveGoalsAsync(goals);

                // Notify listeners that goals changed
                GoalsChanged?.Invoke(this, new GoalChangedEventArgs(_projectId ?? string.Empty, GoalChangeType.Delete, deletedGoal));
            }
        }
        catch (Exception ex)
        {
            ShowError($"Failed to delete goal: {ex.Message}");
        }
        finally
        {
            CancelDelete();
            await LoadGoalsAsync(keepError: true);
        }
    }

    /// <summary>
    /// Cancels the delete operation and closes the dialog
    /// </summary>
    private void CancelDelete()
    {
        DeletingGoal = null;
        ShowDeleteConfirm = false;
    }

    /// <summary>
    /// Saves the current editing goal (creates new or updates existing)
    /// </summary>
    private async Task SaveGoalAsync()
    {
        if (EditingGoal == null || _goalStore == null)
        {
            CancelGoalEdit();
            return;
        }

        try
        {
            var goals = await _goalStore.LoadGoalsAsync();

            // Check if this is a new goal (no existing ID)
            var isNewGoal = string.IsNullOrEmpty(EditingGoal.Id) || !goals.Any(g => g.Id == EditingGoal.Id);
            ProjectGoal? savedGoal = null;

            if (isNewGoal)
            {
                // Create new goal
                EditingGoal.Id = Guid.NewGuid().ToString();
                EditingGoal.CreatedAt = DateTime.UtcNow;
                EditingGoal.ProjectId = _projectId;

                if (string.IsNullOrWhiteSpace(EditingGoal.WorkingFolder) && !string.IsNullOrWhiteSpace(_workingDirectory))
                {
                    EditingGoal.WorkingFolder = _workingDirectory;
                }

                goals.Add(EditingGoal);
                savedGoal = EditingGoal;
            }
            else
            {
                // Update existing goal
                var existingGoal = goals.FirstOrDefault(g => g.Id == EditingGoal.Id);
                if (existingGoal != null)
                {
                    existingGoal.Description = EditingGoal.Description;
                    existingGoal.WorkingFolder = EditingGoal.WorkingFolder;
                    existingGoal.Status = EditingGoal.Status;
                    existingGoal.SuccessCriteria = EditingGoal.SuccessCriteria;
                    existingGoal.Milestones = EditingGoal.Milestones;
                    existingGoal.Plan = EditingGoal.Plan;
                    existingGoal.DownloadedDocs = EditingGoal.DownloadedDocs;
                    existingGoal.UpdatedAt = DateTime.UtcNow;
                    savedGoal = existingGoal;
                }
            }

            await _goalStore.SaveGoalsAsync(goals);

            // Notify listeners that goals changed
            if (savedGoal != null)
            {
                GoalsChanged?.Invoke(this, new GoalChangedEventArgs(
                    _projectId ?? string.Empty,
                    isNewGoal ? GoalChangeType.Add : GoalChangeType.Update,
                    savedGoal));
            }
        }
        catch (GoalGateRefusedException refused) when (EditingGoal != null)
        {
            // The editor asked for Completed. Everything else it changed has been saved.
            GateGoal = EditingGoal;
            GateOutstanding = new ObservableCollection<string>(refused.Outstanding);
            ShowGateDialog = true;
        }
        catch (Exception ex)
        {
            // Includes the conflict raised when someone else changed the same field meanwhile.
            ShowError($"Failed to save goal: {ex.Message}");
        }
        finally
        {
            CancelGoalEdit();
            await LoadGoalsAsync(keepError: true);
        }
    }

    /// <summary>
    /// Cancels the goal edit and closes the dialog
    /// </summary>
    private void CancelGoalEdit()
    {
        EditingGoal = null;
        ShowGoalEditor = false;
    }

    /// <summary>
    /// Creates a new goal and adds it to storage
    /// </summary>
    public async Task CreateGoalAsync(ProjectGoal goal)
    {
        if (_goalStore == null) return;

        try
        {
            var goals = await _goalStore.LoadGoalsAsync();
            goal.Id = Guid.NewGuid().ToString();
            goal.CreatedAt = DateTime.UtcNow;
            goal.UpdatedAt = DateTime.UtcNow;
            goal.ProjectId = _projectId;
            
            if (string.IsNullOrWhiteSpace(goal.WorkingFolder) && !string.IsNullOrWhiteSpace(_workingDirectory))
            {
                goal.WorkingFolder = _workingDirectory;
            }
            
            goals.Add(goal);
            await _goalStore.SaveGoalsAsync(goals);
            await LoadGoalsAsync();
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorMessage = $"Failed to create goal: {ex.Message}";
        }
    }

    /// <summary>
    /// Updates an existing goal in storage
    /// </summary>
    public async Task UpdateGoalAsync(ProjectGoal updatedGoal)
    {
        if (_goalStore == null) return;

        try
        {
            var goals = await _goalStore.LoadGoalsAsync();
            var existingGoal = goals.FirstOrDefault(g => g.Id == updatedGoal.Id);
            
            if (existingGoal != null)
            {
                existingGoal.Description = updatedGoal.Description;
                existingGoal.WorkingFolder = updatedGoal.WorkingFolder;
                existingGoal.SuccessCriteria = updatedGoal.SuccessCriteria;
                existingGoal.Milestones = updatedGoal.Milestones;
                existingGoal.Plan = updatedGoal.Plan;
                existingGoal.DownloadedDocs = updatedGoal.DownloadedDocs;
                existingGoal.UpdatedAt = DateTime.UtcNow;

                await _goalStore.SaveGoalsAsync(goals);
                await LoadGoalsAsync();

                // Notify listeners that goals changed
                GoalsChanged?.Invoke(this, new GoalChangedEventArgs(_projectId ?? string.Empty, GoalChangeType.Update, existingGoal));
            }
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorMessage = $"Failed to update goal: {ex.Message}";
        }
    }
}

/// <summary>
/// Event args for goal change events
/// </summary>
public class GoalChangedEventArgs : EventArgs
{
    public string ProjectId { get; }
    public GoalChangeType ChangeType { get; }
    public ProjectGoal? Goal { get; }

    public GoalChangedEventArgs(string projectId, GoalChangeType changeType, ProjectGoal? goal = null)
    {
        ProjectId = projectId;
        ChangeType = changeType;
        Goal = goal;
    }
}

/// <summary>One change a model proposed to a criterion the human wrote.</summary>
public sealed record ScopeChangeItem(string Id, string Text);

public enum GoalChangeType
{
    Add,
    Update,
    Delete,
    Move
}
