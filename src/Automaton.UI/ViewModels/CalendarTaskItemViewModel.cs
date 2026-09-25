using Automaton.Core.Models;
using Automaton.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Row wrapper for a calendar task in the agenda and in chat task cards. Carries the underlying
/// <see cref="CalendarTask"/> plus transient execution state: <see cref="IsExecuting"/> is set by the
/// scheduler in this process, while a claim held by another process shows through
/// <see cref="CalendarTask.IsClaimed"/>. Both render as "Running".
/// </summary>
public partial class CalendarTaskItemViewModel : ObservableObject
{
    private static readonly string[] DerivedProperties =
    [
        nameof(ScheduleText), nameof(NextText), nameof(StateText), nameof(Group), nameof(LastResult), nameof(HasError), nameof(IsBusy)
    ];

    [ObservableProperty] private CalendarTask _task;
    [ObservableProperty] private bool _isExecuting;
    [ObservableProperty] private string _executionStatus = string.Empty;
    [ObservableProperty] private string _threadLabel = "Choose a chat";

    /// <summary>Set by the first click on Delete; the second click deletes. Deleting cannot be undone.</summary>
    [ObservableProperty] private bool _isConfirmingDelete;

    public string DeleteButtonText => IsConfirmingDelete ? "Really delete?" : "Delete";

    partial void OnIsConfirmingDeleteChanged(bool value)
    {
        OnPropertyChanged(nameof(DeleteButtonText));
    }

    public CalendarTaskItemViewModel(CalendarTask task)
    {
        _task = task ?? throw new ArgumentNullException(nameof(task));
    }

    /// <summary>True when any process is running this task.</summary>
    public bool IsBusy => IsExecuting || Task.IsClaimed;

    public string ScheduleText => CalendarSchedule.Describe(Task);

    public string NextText
    {
        get
        {
            var next = SafeNext();
            return next.HasValue ? $"Next: {next.Value.ToLocalTime():ddd dd MMM, HH:mm}" : "No upcoming run";
        }
    }

    public string StateText
    {
        get
        {
            if (IsBusy)
            {
                return "Running";
            }

            return Task.Status == CalendarTaskStatus.Pending ? "Active" : Task.Status.ToString();
        }
    }

    public string Group
    {
        get
        {
            if (IsBusy)
            {
                return "Running";
            }

            if (Task.LastRunError != null)
            {
                return "Needs attention";
            }

            if (Task.Status != CalendarTaskStatus.Pending)
            {
                return StateText;
            }

            return SafeNext()?.ToLocalTime().Date <= DateTime.Today ? "Today" : "Later";
        }
    }

    public string LastResult
    {
        get
        {
            if (Task.LastRunError != null)
            {
                return Task.LastRunError;
            }

            return Task.LastRunAt.HasValue
                ? $"Last run succeeded · {Task.LastRunAt.Value.ToLocalTime():dd MMM HH:mm}"
                : "Has not run yet";
        }
    }

    public bool HasError => Task.LastRunError != null;

    /// <summary>Re-evaluates every derived property after the task or execution state changes.</summary>
    public void Refresh()
    {
        foreach (var name in DerivedProperties)
        {
            OnPropertyChanged(name);
        }
    }

    partial void OnTaskChanged(CalendarTask value)
    {
        Refresh();
    }

    partial void OnIsExecutingChanged(bool value)
    {
        Refresh();
    }

    private DateTime? SafeNext()
    {
        try
        {
            return CalendarSchedule.NextRunUtc(Task);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"CalendarTaskItemViewModel.SafeNext: task {Task.Id} has an invalid schedule: {ex.Message}");
            return null;
        }
    }
}

/// <summary>One cell of the month grid.</summary>
public record CalendarDay(DateTime Date, string Label, string CountText, bool InMonth);
