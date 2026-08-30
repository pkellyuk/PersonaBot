using System.Text;
using Automaton.Core.Services;
using Automaton.Tools.Tools;

namespace Automaton.Cli.Pages;

/// <summary>
/// Goals page: lists the per-project goals stored via the <c>set_goals</c>
/// tool (<see cref="GoalStore"/>), newest first. Read-only for now.
/// </summary>
internal sealed class GoalsPage : TextPageBase
{
    public GoalsPage()
        : base("goals", "Goals")
    {
    }

    protected override async Task<string> BuildContentAsync()
    {
        var projectRows = ConfigDatabase.Instance.GetAllProjects();

        var sb = new StringBuilder();
        sb.AppendLine("Goals");
        sb.AppendLine("=====");

        if (projectRows.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("No projects yet. Goals are stored per project via set_goals.");
            return sb.ToString();
        }

        var anyGoals = false;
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
            if (goals.Count == 0)
            {
                continue;
            }

            anyGoals = true;
            sb.AppendLine();
            sb.AppendLine($"## {displayName}");
            foreach (var goal in goals)
            {
                sb.AppendLine($"  [{goal.Status}] {Truncate(goal.Description, 100)}");
                if (goal.SuccessCriteria is { Count: > 0 })
                {
                    sb.AppendLine($"      success: {goal.SuccessCriteria.Count} criteria");
                }
            }
        }

        if (!anyGoals)
        {
            sb.AppendLine();
            sb.AppendLine("No goals yet. Create one with set_goals.");
        }

        return sb.ToString();
    }
}
