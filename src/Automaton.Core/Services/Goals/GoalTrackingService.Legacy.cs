using System;
using System.Collections.Generic;
using System.Linq;
using Automaton.Core.Models.Goals;

namespace Automaton.Core.Services.Goals;

/// <summary>One milestone as the legacy tools and the remote protocol describe it.</summary>
public sealed class LegacyMilestone
{
    public string? Id { get; set; }
    public string? Description { get; set; }
    public List<string>? Criteria { get; set; }
    public List<string>? DependsOn { get; set; }
}

public sealed partial class GoalTrackingService
{
    /// <summary>
    /// Milestones, then plan steps, as one ordered task list. A milestone's own criteria ride
    /// along as a bulleted tail, and its dependsOn ids are mapped to the ShortIds the tasks
    /// will get - T1, T2… in order, which holds for a list created in one go.
    /// </summary>
    public static List<GoalTaskDraft> ToTaskDrafts(IEnumerable<LegacyMilestone>? milestones, IEnumerable<string>? plan)
    {
        var drafts = new List<GoalTaskDraft>();
        var kept = (milestones ?? Enumerable.Empty<LegacyMilestone>())
            .Where(milestone => milestone != null && !string.IsNullOrWhiteSpace(milestone.Description))
            .ToList();

        var shortIdByMilestone = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < kept.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(kept[i].Id))
            {
                shortIdByMilestone[kept[i].Id!] = $"T{i + 1}";
            }
        }

        for (var i = 0; i < kept.Count; i++)
        {
            var milestone = kept[i];
            var description = milestone.Description!.Trim();
            var criteria = (milestone.Criteria ?? new List<string>()).Where(item => !string.IsNullOrWhiteSpace(item)).ToList();
            if (criteria.Count > 0)
            {
                description += "\n" + string.Join("\n", criteria.Select(item => $"- {item.Trim()}"));
            }

            var own = $"T{i + 1}";
            var dependsOn = (milestone.DependsOn ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id) && shortIdByMilestone.ContainsKey(id))
                .Select(id => shortIdByMilestone[id])
                .Where(shortId => !string.Equals(shortId, own, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            drafts.Add(new GoalTaskDraft { Description = description, DependsOn = dependsOn });
        }

        foreach (var step in plan ?? Enumerable.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(step))
            {
                continue;
            }

            drafts.Add(new GoalTaskDraft { Description = step.Trim() });
        }

        return drafts;
    }

    /// <summary>
    /// Applies a plan edited as a list of strings without losing progress: a step whose text
    /// is unchanged keeps its task and its status, new text becomes a new task at the end,
    /// and text that has gone removes its task. One transaction, so a refusal part-way
    /// leaves the plan exactly as it was.
    /// </summary>
    public TrackedGoal MergeTaskDescriptions(GoalCaller caller, string goalId, IEnumerable<string> descriptions)
    {
        if (descriptions == null)
        {
            throw new ArgumentNullException(nameof(descriptions));
        }

        var wanted = descriptions.Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => text.Trim()).ToList();
        AutomatonDebug.Log($"GoalTrackingService.MergeTaskDescriptions: Entry - goalId={goalId}, wanted={wanted.Count}, caller={caller}");

        var added = 0;
        var removed = 0;
        Mutate(caller, goalId, null, context =>
        {
            // Match as a multiset, so two steps with the same text are two tasks.
            var unmatched = new List<string>(wanted);
            var toRemove = new List<GoalTask>();
            foreach (var task in context.Goal.Tasks)
            {
                if (unmatched.Remove(task.Description))
                {
                    continue;
                }

                toRemove.Add(task);
            }

            foreach (var task in toRemove)
            {
                RequireHolderOrHuman(context, task, "remove");
                var dependants = context.Goal.Tasks
                    .Where(other => !toRemove.Contains(other) && other.DependsOn.Contains(task.ShortId, StringComparer.OrdinalIgnoreCase))
                    .Select(other => other.ShortId)
                    .ToList();
                if (dependants.Count > 0)
                {
                    throw new GoalRuleException($"{task.ShortId} cannot be removed because {string.Join(", ", dependants)} depend on it. Remove that dependency first.");
                }
            }

            foreach (var task in toRemove)
            {
                context.Execute("DELETE FROM GoalTasks WHERE Id = @Id", P("@Id", task.Id));
                context.Goal.Tasks.Remove(task);
                context.Journal(GoalJournalKinds.Scope, $"removed {task.ShortId} ({task.Status}): {Truncate(task.Description, 200)}");
                removed++;
            }

            foreach (var text in unmatched)
            {
                var task = InsertTask(context, text, context.Goal.Tasks.Count + 1, new List<string>());
                context.Goal.Tasks.Add(task);
                context.Journal(GoalJournalKinds.Scope, $"added {task.ShortId}: {Truncate(task.Description, 200)}", task.Id);
                added++;
            }

            if (added == 0 && removed == 0)
            {
                return;
            }

            Renumber(context);
            context.BumpWork();
            if (added > 0)
            {
                ReopenIfClosed(context, $"{added} task(s) added");
            }
        });

        AutomatonDebug.Log($"GoalTrackingService.MergeTaskDescriptions: Exit - goalId={goalId}, added={added}, removed={removed}");
        return GetGoal(caller, goalId);
    }
}
