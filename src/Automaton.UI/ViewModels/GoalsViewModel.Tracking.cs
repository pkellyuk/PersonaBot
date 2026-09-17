using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services;
using Automaton.Core.Services.Goals;
using Automaton.Tools.Tools;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The tracking panel of a goal (GOALSUPDATE.md §9): its tasks with their status, holder and
/// evidence; its criteria with the proof each needs; its journal; and the chats that have
/// worked on it. Everything here acts as the human, so it may do what a model may not:
/// confirm a criterion, release someone else's claim, change what proof is required.
/// </summary>
public partial class GoalsViewModel
{
    /// <summary>Raised to put the current chat to work on a goal: (goal id, goal title, starter text).</summary>
    public event Action<string, string, string>? WorkOnGoalRequested;

    [ObservableProperty]
    private bool _showTrackingPanel;

    [ObservableProperty]
    private ProjectGoal? _trackingGoal;

    [ObservableProperty]
    private ObservableCollection<GoalTaskRow> _trackingTasks = new();

    [ObservableProperty]
    private ObservableCollection<GoalCriterionRow> _trackingCriteria = new();

    [ObservableProperty]
    private ObservableCollection<GoalJournalRow> _trackingJournal = new();

    [ObservableProperty]
    private ObservableCollection<string> _trackingConversations = new();

    [ObservableProperty]
    private string _trackingMessage = string.Empty;

    [ObservableProperty]
    private string _newTaskText = string.Empty;

    [ObservableProperty]
    private string _newCriterionText = string.Empty;

    [ObservableProperty]
    private string _newCriterionCommand = string.Empty;

    [ObservableProperty]
    private string _newNoteText = string.Empty;

    [ObservableProperty]
    private bool _newNoteIsDecision = true;

    /// <summary>Whether this project's chats are shown their goal's status with every message.</summary>
    [ObservableProperty]
    private bool _digestEnabled = true;

    private bool _suppressDigestWrite;

    public ICommand OpenTrackingCommand { get; private set; } = null!;
    public ICommand CloseTrackingCommand { get; private set; } = null!;
    public ICommand WorkOnGoalCommand { get; private set; } = null!;
    public ICommand AddTaskCommand { get; private set; } = null!;
    public ICommand TaskDoneCommand { get; private set; } = null!;
    public ICommand TaskTodoCommand { get; private set; } = null!;
    public ICommand TaskUpCommand { get; private set; } = null!;
    public ICommand TaskDownCommand { get; private set; } = null!;
    public ICommand RemoveTaskCommand { get; private set; } = null!;
    public ICommand AddCriterionCommand { get; private set; } = null!;
    public ICommand ConfirmCriterionCommand { get; private set; } = null!;
    public ICommand UnconfirmCriterionCommand { get; private set; } = null!;
    public ICommand RemoveCriterionCommand { get; private set; } = null!;
    public ICommand RunTrackingCheckCommand { get; private set; } = null!;
    public ICommand AddNoteCommand { get; private set; } = null!;

    private void InitializeTrackingCommands()
    {
        OpenTrackingCommand = new AsyncRelayCommand<ProjectGoal>(OpenTrackingAsync);
        CloseTrackingCommand = new RelayCommand(CloseTracking);
        WorkOnGoalCommand = new RelayCommand(WorkOnGoal);
        AddTaskCommand = new AsyncRelayCommand(() => TrackAsync("add the task", service =>
        {
            service.AddTask(HumanCaller(), TrackingGoal!.Id, NewTaskText);
            NewTaskText = string.Empty;
        }, () => !string.IsNullOrWhiteSpace(NewTaskText)));
        TaskDoneCommand = new AsyncRelayCommand<GoalTaskRow>(row => TrackAsync("mark the task done", service =>
            service.SetTaskStatus(HumanCaller(), TrackingGoal!.Id, row!.ShortId, GoalTaskStatus.Done, evidence: "marked done by the human"), () => row != null));
        TaskTodoCommand = new AsyncRelayCommand<GoalTaskRow>(row => TrackAsync("put the task back", service =>
            service.SetTaskStatus(HumanCaller(), TrackingGoal!.Id, row!.ShortId, GoalTaskStatus.Todo), () => row != null));
        TaskUpCommand = new AsyncRelayCommand<GoalTaskRow>(row => MoveTaskAsync(row, -1));
        TaskDownCommand = new AsyncRelayCommand<GoalTaskRow>(row => MoveTaskAsync(row, 1));
        RemoveTaskCommand = new AsyncRelayCommand<GoalTaskRow>(row => TrackAsync("remove the task", service =>
            service.RemoveTask(HumanCaller(), TrackingGoal!.Id, row!.ShortId), () => row != null));
        AddCriterionCommand = new AsyncRelayCommand(() => TrackAsync("add the criterion", service =>
        {
            service.AddCriterion(HumanCaller(), TrackingGoal!.Id, new GoalCriterionDraft
            {
                Description = NewCriterionText,
                CheckCommand = string.IsNullOrWhiteSpace(NewCriterionCommand) ? null : NewCriterionCommand
            });
            NewCriterionText = string.Empty;
            NewCriterionCommand = string.Empty;
        }, () => !string.IsNullOrWhiteSpace(NewCriterionText)));
        ConfirmCriterionCommand = new AsyncRelayCommand<GoalCriterionRow>(row => TrackAsync("confirm the criterion", service =>
            service.SetCriterionStatus(HumanCaller(), TrackingGoal!.Id, row!.ShortId, GoalCriterionStatus.Met, null), () => row != null));
        UnconfirmCriterionCommand = new AsyncRelayCommand<GoalCriterionRow>(row => TrackAsync("reset the criterion", service =>
            service.SetCriterionStatus(HumanCaller(), TrackingGoal!.Id, row!.ShortId, GoalCriterionStatus.Unverified, null), () => row != null));
        RemoveCriterionCommand = new AsyncRelayCommand<GoalCriterionRow>(row => TrackAsync("remove the criterion", service =>
            service.RemoveCriterion(HumanCaller(), TrackingGoal!.Id, row!.ShortId), () => row != null));
        RunTrackingCheckCommand = new AsyncRelayCommand<GoalCriterionRow>(RunTrackingCheckAsync);
        AddNoteCommand = new AsyncRelayCommand(() => TrackAsync("add the note", service =>
        {
            service.AppendJournal(HumanCaller(), TrackingGoal!.Id, NewNoteIsDecision ? "decision" : "note", NewNoteText);
            NewNoteText = string.Empty;
        }, () => !string.IsNullOrWhiteSpace(NewNoteText)));
    }

    private GoalCaller HumanCaller()
    {
        return GoalCaller.ForHuman(_projectId ?? string.Empty);
    }

    private async Task OpenTrackingAsync(ProjectGoal? goal)
    {
        if (goal == null || _goalService == null || string.IsNullOrWhiteSpace(_projectId))
        {
            return;
        }

        AutomatonDebug.Log($"GoalsViewModel.OpenTrackingAsync: Entry - goal={goal.Id}");
        TrackingGoal = goal;
        TrackingMessage = string.Empty;
        ShowTrackingPanel = true;
        await ReloadTrackingAsync();
    }

    private void CloseTracking()
    {
        ShowTrackingPanel = false;
        TrackingGoal = null;
        TrackingMessage = string.Empty;
        _ = LoadGoalsAsync(keepError: true);
    }

    /// <summary>
    /// Runs one change as the human, then shows what is stored now. A refusal - a task others
    /// depend on, say - is shown in the panel in the service's own words, and changes nothing.
    /// </summary>
    private async Task TrackAsync(string what, Action<GoalTrackingService> change, Func<bool>? when = null)
    {
        if (TrackingGoal == null || _goalService == null || string.IsNullOrWhiteSpace(_projectId))
        {
            return;
        }

        if (when != null && !when())
        {
            return;
        }

        try
        {
            var service = _goalService;
            await Task.Run(() => change(service));
            TrackingMessage = string.Empty;
            AutomatonDebug.Log($"GoalsViewModel.TrackAsync: {what} on {TrackingGoal.Id} - done");
        }
        catch (Exception ex)
        {
            TrackingMessage = $"Could not {what}: {ex.Message}";
            AutomatonDebug.LogWarning($"GoalsViewModel.TrackAsync: {TrackingMessage}");
        }

        await ReloadTrackingAsync();
    }

    private async Task MoveTaskAsync(GoalTaskRow? row, int direction)
    {
        if (row == null)
        {
            return;
        }

        var ordered = TrackingTasks.OrderBy(task => task.Ordinal).ToList();
        var index = ordered.FindIndex(task => task.ShortId == row.ShortId);
        var target = index + direction;
        if (index < 0 || target < 0 || target >= ordered.Count)
        {
            return;
        }

        // "After" the task that should end up just above it; null puts it first.
        string? after = direction < 0
            ? (target == 0 ? null : ordered[target - 1].ShortId)
            : ordered[target].ShortId;

        await TrackAsync("move the task", service => service.MoveTask(HumanCaller(), TrackingGoal!.Id, row.ShortId, after));
    }

    private async Task RunTrackingCheckAsync(GoalCriterionRow? row)
    {
        if (row == null || TrackingGoal == null || _goalService == null || IsRunningCheck)
        {
            return;
        }

        IsRunningCheck = true;
        TrackingMessage = $"Running the check for {row.ShortId}: {row.CheckCommand}";
        try
        {
            var service = _goalService;
            var goalId = TrackingGoal.Id;
            var caller = HumanCaller();

            // Pressing the button is the human's approval, so no permission prompt follows it.
            var outcomes = await Task.Run(() => service.RunChecksAsync(caller, goalId, row.ShortId, new ShellGoalCheckRunner(), approve: null));
            var outcome = outcomes.FirstOrDefault();
            TrackingMessage = outcome == null
                ? "The check did not run."
                : $"{outcome.ShortId}: {outcome.Result}{(outcome.ExitCode.HasValue ? $" (exit {outcome.ExitCode})" : string.Empty)} in {outcome.Duration.TotalSeconds:0.0}s{(string.IsNullOrWhiteSpace(outcome.Explanation) ? string.Empty : $" - {outcome.Explanation}")}";
        }
        catch (Exception ex)
        {
            TrackingMessage = $"The check could not be run: {ex.Message}";
        }
        finally
        {
            IsRunningCheck = false;
        }

        AutomatonDebug.Log($"GoalsViewModel.RunTrackingCheckAsync: {TrackingMessage}");
        await ReloadTrackingAsync();
    }

    private void OnCriterionProofChanged(GoalCriterionRow row, string proof)
    {
        if (!Enum.TryParse<GoalProofKind>(proof, ignoreCase: true, out var kind))
        {
            return;
        }

        _ = TrackAsync("change the proof it needs", service =>
            service.UpdateCriterion(HumanCaller(), TrackingGoal!.Id, row.ShortId, null, GoalTrackingService.CheckCommandChange.None, kind));
    }

    private void WorkOnGoal()
    {
        var goal = TrackingGoal;
        if (goal == null)
        {
            return;
        }

        var next = TrackingTasks.FirstOrDefault(task => task.Status == nameof(GoalTaskStatus.Todo));
        var starter = next == null
            ? $"Carry on with the goal \"{goal.Title}\"."
            : $"Carry on with the goal \"{goal.Title}\", starting with {next.ShortId}: {next.Description.Split('\n')[0]}";
        AutomatonDebug.Log($"GoalsViewModel.WorkOnGoal: goal={goal.Id}");
        WorkOnGoalRequested?.Invoke(goal.Id, goal.Title, starter);
        TrackingMessage = "The current chat is now working on this goal. Its status will be shown to the model with every message.";
    }

    partial void OnDigestEnabledChanged(bool value)
    {
        if (_suppressDigestWrite || _goalService == null || string.IsNullOrWhiteSpace(_projectId))
        {
            return;
        }

        var service = _goalService;
        var projectId = _projectId;
        _ = Task.Run(() => service.SetDigestEnabled(projectId, value));
    }

    private async Task ReloadTrackingAsync()
    {
        var goalId = TrackingGoal?.Id;
        if (goalId == null || _goalService == null || string.IsNullOrWhiteSpace(_projectId))
        {
            return;
        }

        try
        {
            var service = _goalService;
            var projectId = _projectId;
            var caller = HumanCaller();
            var (goal, journal, conversations, digest) = await Task.Run(() => (
                service.GetGoal(caller, goalId),
                service.ReadJournal(caller, goalId, 60),
                service.ListConversations(caller, goalId),
                service.IsDigestEnabled(projectId, null)));

            TrackingTasks = new ObservableCollection<GoalTaskRow>(goal.Tasks.OrderBy(task => task.Ordinal).Select(task => new GoalTaskRow(task)));
            TrackingCriteria = new ObservableCollection<GoalCriterionRow>(goal.Criteria.OrderBy(criterion => criterion.Ordinal).Select(criterion => new GoalCriterionRow(criterion, OnCriterionProofChanged)));
            TrackingJournal = new ObservableCollection<GoalJournalRow>(journal.OrderByDescending(entry => entry.Id).Select(entry => new GoalJournalRow(entry)));
            TrackingConversations = new ObservableCollection<string>(conversations.Select(link => $"{link.StateId}   last {link.LastAt.ToLocalTime():yyyy-MM-dd HH:mm}"));

            _suppressDigestWrite = true;
            DigestEnabled = digest;
            _suppressDigestWrite = false;

            var refreshed = (await _goalStore!.LoadGoalsAsync()).FirstOrDefault(candidate => candidate.Id == goalId);
            if (refreshed != null)
            {
                TrackingGoal = refreshed;
            }
        }
        catch (GoalNotFoundException)
        {
            TrackingMessage = "This goal no longer exists.";
            CloseTracking();
        }
        catch (Exception ex)
        {
            TrackingMessage = $"Could not load the goal: {ex.Message}";
            AutomatonDebug.LogError($"GoalsViewModel.ReloadTrackingAsync: {ex.Message}");
        }
    }
}

/// <summary>One task as the tracking panel shows it.</summary>
public sealed class GoalTaskRow
{
    public GoalTaskRow(GoalTask task)
    {
        if (task == null)
        {
            throw new ArgumentNullException(nameof(task));
        }

        ShortId = task.ShortId;
        Ordinal = task.Ordinal;
        Description = task.Description;
        Status = task.Status.ToString();
        Note = task.Status == GoalTaskStatus.Blocked ? task.BlockedReason : task.Note;
        Evidence = string.IsNullOrWhiteSpace(task.Evidence) ? null : $"{task.EvidenceBy ?? "?"}: {task.Evidence}";
        Holder = task.ClaimedBy;
        DependsOnText = task.DependsOn.Count == 0 ? null : "after " + string.Join(", ", task.DependsOn);
        NeedsReview = task.NeedsReview;
        IsFinished = task.IsFinished;
    }

    public string ShortId { get; }
    public int Ordinal { get; }
    public string Description { get; }
    public string Status { get; }
    public string? Note { get; }
    public string? Evidence { get; }
    public string? Holder { get; }
    public string? DependsOnText { get; }
    public bool NeedsReview { get; }
    public bool IsFinished { get; }
    public bool IsOpen => !IsFinished;
    public bool HasNote => !string.IsNullOrWhiteSpace(Note);
    public bool HasEvidence => !string.IsNullOrWhiteSpace(Evidence);
    public bool HasHolder => !string.IsNullOrWhiteSpace(Holder);
    public bool HasDependsOn => !string.IsNullOrWhiteSpace(DependsOnText);
    public string HolderText => $"held by {Holder}";
}

/// <summary>One criterion as the tracking panel shows it.</summary>
public sealed class GoalCriterionRow
{
    private readonly Action<GoalCriterionRow, string> _proofChanged;
    private string _requiredProof;

    public GoalCriterionRow(GoalCriterion criterion, Action<GoalCriterionRow, string> proofChanged)
    {
        if (criterion == null)
        {
            throw new ArgumentNullException(nameof(criterion));
        }

        _proofChanged = proofChanged ?? throw new ArgumentNullException(nameof(proofChanged));
        _requiredProof = criterion.RequiredProof.ToString();
        ShortId = criterion.ShortId;
        Description = criterion.Description;
        StatusText = criterion.IsSatisfied ? $"Met by {criterion.MetBy}" : criterion.Status.ToString();
        CheckCommand = criterion.CheckCommand;
        Evidence = criterion.Evidence;
        AuthorText = $"written by {criterion.Author.ToString().ToLowerInvariant()}";
        IsSatisfied = criterion.IsSatisfied;
        ProofChoices = criterion.HasCheckCommand ? new[] { "Any", "Check", "Human" } : new[] { "Any", "Human" };
    }

    public string ShortId { get; }
    public string Description { get; }
    public string StatusText { get; }
    public string? CheckCommand { get; }
    public string? Evidence { get; }
    public string AuthorText { get; }
    public bool IsSatisfied { get; }
    public bool CanConfirm => !IsSatisfied;
    public bool HasCheckCommand => !string.IsNullOrWhiteSpace(CheckCommand);
    public bool HasEvidence => !string.IsNullOrWhiteSpace(Evidence);
    public IReadOnlyList<string> ProofChoices { get; }

    /// <summary>Two-way bound to the picker. Setting it to a different value changes the stored requirement.</summary>
    public string RequiredProof
    {
        get => _requiredProof;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || string.Equals(value, _requiredProof, StringComparison.Ordinal))
            {
                return;
            }

            _requiredProof = value;
            _proofChanged(this, value);
        }
    }
}

/// <summary>One journal entry as the tracking panel shows it.</summary>
public sealed class GoalJournalRow
{
    public GoalJournalRow(GoalJournalEntry entry)
    {
        if (entry == null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        Header = $"{entry.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}  {entry.Kind.ToLowerInvariant()}  ({entry.Author.ToString().ToLowerInvariant()})";
        Content = entry.Content;
        IsDeliberate = entry.Kind == GoalJournalKinds.Decision || entry.Kind == GoalJournalKinds.Note || entry.Kind == GoalJournalKinds.Attempt;
    }

    public string Header { get; }
    public string Content { get; }

    /// <summary>Written on purpose by someone, as opposed to recorded by the system.</summary>
    public bool IsDeliberate { get; }
}
