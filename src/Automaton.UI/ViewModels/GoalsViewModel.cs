using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Automaton.Core.Services;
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

    public GoalsViewModel()
    {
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
        _goalStore = new GoalStore(projectId);
        await LoadGoalsAsync();
    }

    private async Task LoadGoalsAsync()
    {
        if (_goalStore == null)
        {
            // Design-time or not initialized
            LoadDesignTimeData();
            return;
        }

        IsLoading = true;
        HasError = false;
        ErrorMessage = string.Empty;

        try
        {
            var goals = await _goalStore.LoadGoalsAsync();

            ActiveGoals.Clear();
            BacklogGoals.Clear();
            BlockedGoals.Clear();
            CompletedGoals.Clear();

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
                    case GoalStatus.Cancelled:
                        // Don't show cancelled goals on the board
                        break;
                }
            }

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
        catch (Exception ex)
        {
            HasError = true;
            ErrorMessage = $"Failed to update goal status: {ex.Message}";
        }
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
            WorkingFolder = "C:\\Users\\developer\\dev\\automaton",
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
            WorkingFolder = "C:\\Users\\developer\\dev\\automaton",
            Status = GoalStatus.Blocked,
            SuccessCriteria = new() { "Drag cards between columns" },
            CreatedAt = DateTime.UtcNow.AddDays(-5),
            UpdatedAt = DateTime.UtcNow.AddDays(-1)
        });

        CompletedGoals.Add(new ProjectGoal
        {
            Id = Guid.NewGuid().ToString(),
            Description = "Set up Project Structure",
            WorkingFolder = "C:\\Users\\developer\\dev\\automaton",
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
            HasError = true;
            ErrorMessage = $"Failed to delete goal: {ex.Message}";
        }
        finally
        {
            CancelDelete();
            await LoadGoalsAsync();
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
        catch (Exception ex)
        {
            HasError = true;
            ErrorMessage = $"Failed to save goal: {ex.Message}";
        }
        finally
        {
            CancelGoalEdit();
            await LoadGoalsAsync();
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

public enum GoalChangeType
{
    Add,
    Update,
    Delete,
    Move
}
