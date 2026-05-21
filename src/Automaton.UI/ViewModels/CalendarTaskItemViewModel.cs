using Automaton.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Row wrapper for a calendar task in the day list. Carries the underlying <see cref="CalendarTask"/>
/// plus transient, observable execution state (busy flag + a one-line status) so a card can show a
/// live progress indicator while the scheduler runs the task. The execution state is UI-only and is
/// never persisted.
/// </summary>
public partial class CalendarTaskItemViewModel : ObservableObject
{
    public CalendarTaskItemViewModel(CalendarTask task)
    {
        Task = task;
    }

    public CalendarTask Task { get; }

    /// <summary>True while this task is currently executing (Run Now or a scheduled fire).</summary>
    [ObservableProperty]
    private bool _isExecuting;

    /// <summary>One-line description of what the running execution is currently doing.</summary>
    [ObservableProperty]
    private string _executionStatus = string.Empty;
}
