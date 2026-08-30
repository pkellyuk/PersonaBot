using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.Tools.Tools;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

/// <summary>
/// Goals page (Phase 3, spec §3.5): lists the per-project goals stored via the
/// <c>set_goals</c> tool (<see cref="GoalStore"/>) with complete / cancel /
/// delete actions on the selected row and an inline prompt for creating a
/// simple goal in the selected project.
/// </summary>
internal sealed class GoalsPage : ListPageBase
{
    /// <summary>Row tag: which project the goal belongs to and the goal itself.</summary>
    private sealed record GoalTag(string ProjectId, ProjectGoal Goal);

    public GoalsPage()
        : base("goals", "Goals")
    {
    }

    protected override async Task<List<PageListItem>> BuildItemsAsync()
    {
        var projectRows = ConfigDatabase.Instance.GetAllProjects();
        if (projectRows.Count == 0)
        {
            return [new PageListItem("No projects yet. Goals are stored per project via set_goals.")];
        }

        var rows = new List<PageListItem>();
        foreach (var row in projectRows)
        {
            var projectId = row["Id"] as string;
            if (string.IsNullOrWhiteSpace(projectId))
            {
                continue;
            }

            var projectName = row["Name"] as string;
            var displayName = !string.IsNullOrWhiteSpace(projectName) ? projectName! : Truncate(projectId, 12);

            var goals = await new GoalStore(projectId).LoadGoalsAsync();
            foreach (var goal in goals)
            {
                rows.Add(new PageListItem(
                    $"[{goal.Status}] {displayName}: {Truncate(goal.Description, 100)}",
                    new GoalTag(projectId, goal)));
            }
        }

        if (rows.Count == 0)
        {
            rows.Add(new PageListItem("No goals yet. Create one with set_goals or press 'n'."));
        }

        return rows;
    }

    protected override string BuildFooter()
    {
        var hint = "↑/↓ select   c complete   x cancel   d delete   n new   r refresh   Esc back";
        if (SelectedItem?.Tag is not GoalTag selected)
        {
            return hint;
        }

        var criteria = selected.Goal.SuccessCriteria.Count > 0 ? $", {selected.Goal.SuccessCriteria.Count} criteria" : string.Empty;
        var milestones = selected.Goal.Milestones.Count > 0 ? $", {selected.Goal.Milestones.Count} milestones" : string.Empty;
        return $"{hint}   — {selected.Goal.Status}{criteria}{milestones}";
    }

    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        var key = args.KeyEvent.Key;
        if (key == (Key)'c' || key == Key.C)
        {
            args.Handled = true;
            _ = ChangeStatusAsync(GoalStatus.Completed, "Completed");
        }
        else if (key == (Key)'x' || key == Key.X)
        {
            args.Handled = true;
            _ = ChangeStatusAsync(GoalStatus.Cancelled, "Cancelled");
        }
        else if (key == (Key)'d' || key == Key.D)
        {
            args.Handled = true;
            _ = DeleteAsync();
        }
        else if (key == (Key)'n' || key == Key.N)
        {
            args.Handled = true;
            _ = CreateAsync();
        }
    }

    private async Task ChangeStatusAsync(GoalStatus status, string label)
    {
        if (SelectedItem?.Tag is not GoalTag selected)
        {
            SetFooter("Select a goal first.");
            return;
        }

        var store = new GoalStore(selected.ProjectId);
        try
        {
            var goals = await store.LoadGoalsAsync();
            var goal = goals.FirstOrDefault(g => g.Id == selected.Goal.Id);
            if (goal == null)
            {
                SetFooter("Selected goal no longer exists; refreshing.");
            }
            else
            {
                goal.Status = status;
                await store.SaveGoalsAsync(goals);
                SetFooter($"{label}: {Truncate(goal.Description, 40)}");
            }
        }
        catch (Exception ex)
        {
            SetFooter($"{label} failed: {ex.Message}");
        }

        Refresh();
    }

    private async Task DeleteAsync()
    {
        if (SelectedItem?.Tag is not GoalTag selected)
        {
            SetFooter("Select a goal first.");
            return;
        }

        var store = new GoalStore(selected.ProjectId);
        try
        {
            var goals = await store.LoadGoalsAsync();
            var removed = goals.RemoveAll(g => g.Id == selected.Goal.Id);
            await store.SaveGoalsAsync(goals);
            SetFooter(removed > 0 ? $"Deleted: {Truncate(selected.Goal.Description, 40)}" : "Selected goal no longer exists.");
        }
        catch (Exception ex)
        {
            SetFooter($"Delete failed: {ex.Message}");
        }

        Refresh();
    }

    private async Task CreateAsync()
    {
        var description = await PromptForTextAsync("New goal description: ");
        if (string.IsNullOrWhiteSpace(description))
        {
            return;
        }

        var projectId = (SelectedItem?.Tag as GoalTag)?.ProjectId
            ?? ConfigDatabase.Instance.GetAllProjects().FirstOrDefault()?["Id"] as string;

        if (string.IsNullOrWhiteSpace(projectId))
        {
            SetFooter("No project to attach the goal to. Create a project first.");
            return;
        }

        var store = new GoalStore(projectId);
        try
        {
            var goals = await store.LoadGoalsAsync();
            goals.Add(new ProjectGoal
            {
                Id = Guid.NewGuid().ToString(),
                ProjectId = projectId,
                Description = description,
                Status = GoalStatus.Active,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await store.SaveGoalsAsync(goals);
            SetFooter($"Created goal: {Truncate(description, 40)}");
        }
        catch (Exception ex)
        {
            SetFooter($"Create failed: {ex.Message}");
        }

        Refresh();
    }
}
