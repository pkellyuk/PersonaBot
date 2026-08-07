using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using Automaton.Core.Models;
using Automaton.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// One goal as the roster shows it. Wraps <see cref="DirectorGoal"/> so live status
/// updates raise change notifications without rebuilding the list - a worker emits a
/// status line every few hundred milliseconds and the row should not flicker.
/// </summary>
public partial class DirectorGoalItemViewModel : ObservableObject
{
    public DirectorGoalItemViewModel(DirectorGoal goal)
    {
        Goal = goal ?? throw new ArgumentNullException(nameof(goal));
    }

    public DirectorGoal Goal { get; private set; }

    public string Id => Goal.Id;
    public string Title => Goal.Title;
    public string? Detail => Goal.Detail;
    public string? WorkerStateId => Goal.WorkerStateId;

    public string StatusText => Goal.Status.ToString();

    public bool IsRunning => Goal.Status == DirectorGoalStatus.Running;
    public bool IsBlocked => Goal.Status == DirectorGoalStatus.Blocked;
    public bool HasWorkerSession => !string.IsNullOrWhiteSpace(Goal.WorkerStateId);
    public bool HasDetail => !string.IsNullOrWhiteSpace(Goal.Detail);

    /// <summary>The worker's current one-liner, or its closing summary once finished.</summary>
    public string? ActivityText => Goal.Status switch
    {
        DirectorGoalStatus.Running => Goal.LastStatus,
        DirectorGoalStatus.Blocked => Goal.BlockedQuestion,
        _ => Goal.Outcome
    };

    public bool HasActivity => !string.IsNullOrWhiteSpace(ActivityText);

    public string ElapsedText
    {
        get
        {
            var elapsed = Goal.Elapsed;
            if (elapsed == null)
            {
                return string.Empty;
            }

            return elapsed.Value.TotalMinutes >= 1
                ? $"{(int)elapsed.Value.TotalMinutes} min"
                : $"{(int)elapsed.Value.TotalSeconds}s";
        }
    }

    /// <summary>Swaps in a newer snapshot and tells the view everything may have moved.</summary>
    public void Update(DirectorGoal goal)
    {
        if (goal == null)
        {
            return;
        }

        Goal = goal;
        RaiseAll();
    }

    /// <summary>Refreshes the derived text without a new snapshot (used for the status line).</summary>
    public void RaiseAll()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(HasDetail));
        OnPropertyChanged(nameof(WorkerStateId));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsBlocked));
        OnPropertyChanged(nameof(HasWorkerSession));
        OnPropertyChanged(nameof(ActivityText));
        OnPropertyChanged(nameof(HasActivity));
        OnPropertyChanged(nameof(ElapsedText));
    }
}

/// <summary>
/// The Director's view: what the workers are doing, what is queued, and what was said
/// out loud.
///
/// Deliberately thin - the voice is the interface. This exists so the human can see at
/// a glance what they have been told, and stop something without having to say so.
/// </summary>
public partial class DirectorViewModel : ViewModelBase
{
    private const int MaxTranscriptLines = 100;

    private readonly DirectorGoalService _goals;
    private readonly VoiceDirectorService _director;
    private readonly Action? _toggleDirector;

    /// <summary>Asks the host to open a worker's underlying chat session.</summary>
    public event Action<string>? OpenWorkerSessionRequested;

    public ObservableCollection<DirectorGoalItemViewModel> Active { get; } = new();
    public ObservableCollection<DirectorGoalItemViewModel> Finished { get; } = new();
    public ObservableCollection<string> Transcript { get; } = new();

    [ObservableProperty]
    private bool _isDirectorActive;

    [ObservableProperty]
    private string _directorStatusText = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    public bool HasActive => Active.Count > 0;
    public bool HasFinished => Finished.Count > 0;
    public bool HasTranscript => Transcript.Count > 0;

    public string RunningSummary
    {
        get
        {
            var running = Active.Count(item => item.IsRunning);
            var queued = Active.Count(item => !item.IsRunning && !item.IsBlocked);
            return $"{running} running · {queued} queued";
        }
    }

    public ICommand ToggleDirectorCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand StopGoalCommand { get; }
    public ICommand StartGoalCommand { get; }
    public ICommand OpenWorkerSessionCommand { get; }

    public DirectorViewModel(
        DirectorGoalService goals,
        VoiceDirectorService director,
        Action? toggleDirector = null)
    {
        AutomatonDebug.Log("DirectorViewModel: Constructor entry");

        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
        _director = director ?? throw new ArgumentNullException(nameof(director));
        _toggleDirector = toggleDirector;

        ToggleDirectorCommand = new RelayCommand(() => _toggleDirector?.Invoke());
        RefreshCommand = new AsyncRelayCommand(LoadAsync);
        StopGoalCommand = new RelayCommand<DirectorGoalItemViewModel?>(StopGoal);
        StartGoalCommand = new AsyncRelayCommand<DirectorGoalItemViewModel?>(StartGoalAsync);
        OpenWorkerSessionCommand = new RelayCommand<DirectorGoalItemViewModel?>(OpenWorkerSession);

        // Live updates. Both fire from background threads, so everything they touch is
        // marshalled onto the UI thread.
        _goals.GoalChanged += OnGoalChanged;
        _director.WorkerStatusChanged += OnWorkerStatusChanged;

        AutomatonDebug.Log("DirectorViewModel: Constructor exit");
    }

    public async Task LoadAsync()
    {
        AutomatonDebug.Log("DirectorViewModel.LoadAsync: Entry");
        IsLoading = true;

        try
        {
            var active = await _goals.ListActiveAsync().ConfigureAwait(true);
            var all = await _goals.ListAsync().ConfigureAwait(true);

            var finished = all
                .Where(goal => goal.IsTerminal)
                .OrderByDescending(goal => goal.FinishedAt ?? goal.CreatedAt)
                .Take(20)
                .ToList();

            Active.Clear();
            foreach (var goal in active)
            {
                Active.Add(new DirectorGoalItemViewModel(goal));
            }

            Finished.Clear();
            foreach (var goal in finished)
            {
                Finished.Add(new DirectorGoalItemViewModel(goal));
            }

            RaiseCollectionState();
            AutomatonDebug.Log($"DirectorViewModel.LoadAsync: Exit - {Active.Count} active, {Finished.Count} finished");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorViewModel.LoadAsync: Failed - {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Records a line of the spoken conversation for the transcript panel.</summary>
    public void AppendTranscript(string speaker, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            Transcript.Add($"{speaker}: {text}");

            while (Transcript.Count > MaxTranscriptLines)
            {
                Transcript.RemoveAt(0);
            }

            OnPropertyChanged(nameof(HasTranscript));
        });
    }

    private void OnGoalChanged(DirectorGoal goal)
    {
        if (goal == null)
        {
            return;
        }

        // A status change can move a goal between the two lists, so reload rather than
        // trying to patch it in place.
        Dispatcher.UIThread.Post(() => LoadAsync().FireAndForget());
    }

    private void OnWorkerStatusChanged(string goalId, string status)
    {
        if (string.IsNullOrWhiteSpace(goalId))
        {
            return;
        }

        // The common case by far: a running worker's one-liner changed. Patch the row
        // in place instead of reloading the whole roster several times a second.
        Dispatcher.UIThread.Post(() =>
        {
            var item = Active.FirstOrDefault(candidate => string.Equals(candidate.Id, goalId, StringComparison.OrdinalIgnoreCase));
            if (item == null)
            {
                return;
            }

            item.Goal.LastStatus = status;
            item.RaiseAll();
        });
    }

    private void StopGoal(DirectorGoalItemViewModel? item)
    {
        if (item == null)
        {
            return;
        }

        AutomatonDebug.Log($"DirectorViewModel.StopGoal: {item.Id}");
        _director.StopGoal(item.Id);
    }

    private async Task StartGoalAsync(DirectorGoalItemViewModel? item)
    {
        if (item == null)
        {
            return;
        }

        AutomatonDebug.Log($"DirectorViewModel.StartGoalAsync: {item.Id}");
        await _director.StartGoalAsync(item.Id).ConfigureAwait(true);
    }

    private void OpenWorkerSession(DirectorGoalItemViewModel? item)
    {
        if (item?.WorkerStateId == null)
        {
            return;
        }

        OpenWorkerSessionRequested?.Invoke(item.WorkerStateId);
    }

    private void RaiseCollectionState()
    {
        OnPropertyChanged(nameof(HasActive));
        OnPropertyChanged(nameof(HasFinished));
        OnPropertyChanged(nameof(HasTranscript));
        OnPropertyChanged(nameof(RunningSummary));
    }
}
