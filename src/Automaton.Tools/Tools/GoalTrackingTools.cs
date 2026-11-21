using System.Text;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services;
using Automaton.Core.Services.Goals;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

// The goal tracking tools (GOALSUPDATE.md §6.1). Narrow on purpose: each changes one named
// thing and answers in a few bounded lines, so the model can record progress as it goes
// without rewriting lists or receiving a page of JSON.

/// <summary>
/// The shared frame of every goal tracking tool: resolve the caller inside the project
/// boundary, run, and turn a refusal into an ordinary result the model can act on.
/// </summary>
internal static class GoalToolRunner
{
    public static async Task<ToolResult> RunAsync(
        string toolId,
        string? projectId,
        string? goalId,
        ToolContext context,
        bool mutation,
        Func<GoalTrackingService, GoalCaller, ToolResult> body)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        if (body == null)
        {
            throw new ArgumentNullException(nameof(body));
        }

        AutomatonDebug.Log($"{toolId}: Entry - session={context.SessionId}, project={context.ProjectId ?? projectId ?? "(none)"}");
        var caller = await GoalProjectScope.ResolveCallerAsync(projectId, context, mutation, goalId);
        var service = GoalToolServices.Create();

        try
        {
            var result = await Task.Run(() => body(service, caller));
            AutomatonDebug.Log($"{toolId}: Exit - {result.Title}, {result.Output.Length} chars");
            return result;
        }
        catch (GoalGateRefusedException ex)
        {
            AutomatonDebug.Log($"{toolId}: Exit - gate refused, {ex.Outstanding.Count} outstanding");
            return GoalText.Refused(ex);
        }
        catch (GoalRuleException ex)
        {
            AutomatonDebug.Log($"{toolId}: Exit - refused: {ex.Message}");
            return GoalText.Refused(ex);
        }
        catch (GoalConflictException ex)
        {
            AutomatonDebug.LogWarning($"{toolId}: Exit - conflict: {ex.Message}");
            return new ToolResult { Title = "Refused", Output = "Refused: " + ex.Message };
        }
        catch (GoalNotFoundException ex)
        {
            AutomatonDebug.LogWarning($"{toolId}: Exit - {ex.Message}");
            return new ToolResult { Title = "Goal not found", Output = ex.Message + ". Call goal_status without a goalId to list this project's goals." };
        }
    }

    public static string Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{name} is required");
        }

        return value.Trim();
    }
}

public class GoalStatusTool : BaseTool<GoalStatusToolParameters>
{
    public override string Id => "goal_status";

    public override string Description =>
        "Where am I? Without goalId: the goal this chat is working on, or the project's active goals. With goalId: that goal's tasks and criteria. " +
        "With item (a task like T3 or a criterion like C2): that one item in full. With offset: the task list from that position. Read-only - it never changes which goal this chat is working on.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "Only needed in a chat that does not belong to a project, and then only when no goal is named or chosen."),
            ["goalId"] = Property("string", "Optional goal to show."),
            ["item"] = Property("string", "Optional task (T3) or criterion (C2) of that goal to show in full."),
            ["offset"] = Property("integer", "Optional position in the task list to start from, when an earlier result said there were more.")
        },
        new List<string>());

    protected override Task<ToolResult> ExecuteInternalAsync(GoalStatusToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        return GoalToolRunner.RunAsync(Id, parameters.ProjectId, parameters.GoalId, context, mutation: false, (service, caller) =>
        {
            if (string.IsNullOrWhiteSpace(parameters.GoalId))
            {
                // The same readout every request carries, on demand.
                var digest = GoalDigestBuilder.Build(service, caller.ProjectId, caller.StateId, context.AvailableToolIds ?? new[] { GoalDigestBuilder.TrackingToolId });
                return new ToolResult { Title = "Goal status", Output = digest ?? "This project has no active goals." };
            }

            var goal = service.GetGoal(caller, parameters.GoalId.Trim());
            service.LinkConversation(caller, goal.Id);

            if (!string.IsNullOrWhiteSpace(parameters.Item))
            {
                return GoalText.Result("Goal item", GoalTrackingText.DescribeItem(goal, parameters.Item!), goal);
            }

            return GoalText.Result("Goal status", GoalTrackingText.Describe(goal, Math.Max(0, parameters.Offset ?? 0)), goal);
        });
    }
}

public class GoalFocusTool : BaseTool<GoalFocusToolParameters>
{
    public override string Id => "goal_focus";

    public override string Description => "Choose the goal this chat is working on. Its status is then shown to you with every message. Marking a task Doing does the same thing.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "Only needed in a chat that does not belong to a project, and then only when no goal is named or chosen."),
            ["goalId"] = Property("string", "The goal to work on.")
        },
        new List<string> { "goalId" });

    protected override Task<ToolResult> ExecuteInternalAsync(GoalFocusToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        var goalId = GoalToolRunner.Require(parameters.GoalId, "goalId");
        return GoalToolRunner.RunAsync(Id, parameters.ProjectId, parameters.GoalId, context, mutation: true, (service, caller) =>
        {
            if (string.IsNullOrWhiteSpace(caller.StateId))
            {
                throw new GoalRuleException("This chat has no identity to bind a goal to.");
            }

            var goal = service.GetGoal(caller, goalId);
            if (!goal.IsActive)
            {
                throw new GoalRuleException($"That goal is {goal.Status}, so there is nothing to work on. Choose an active one.");
            }

            service.Bind(caller, caller.StateId!, goal.Id);
            return GoalText.Result("Goal chosen", "This chat is now working on:\n" + GoalTrackingText.Describe(service.GetGoal(caller, goal.Id), 0), goal);
        });
    }
}

public class GoalTaskTool : BaseTool<GoalTaskToolParameters>
{
    public override string Id => "goal_task";

    // The working method lives here because a tool description is the one instruction that
    // survives every compaction.
    public override string Description =>
        "Record progress on one task of a goal, as you go rather than at the end. Mark it doing before you start and done when it is finished. " +
        "note is where the task stands; evidence is what shows finished work, and done needs it (or ran and saw). " +
        "Half done is doing, with a note saying what is left. Stuck is blocked, with the reason. skipped needs a note saying why.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "Only needed in a chat that does not belong to a project, and then only when no goal is named or chosen."),
            ["goalId"] = Property("string", "The goal the task belongs to."),
            ["task"] = Property("string", "The task, e.g. T3."),
            ["status"] = Property("string", "The task's new status.", GoalTrackingText.TaskStatusValues),
            ["note"] = Property("string", "Where the task stands: what is done so far and what is left. Any status; required for skipped."),
            ["evidence"] = Property("string", "What shows the task is finished, in your own words. Required for done unless ran and saw are given."),
            ["ran"] = Property("string", "Optional: the command you ran or the action you took to verify it."),
            ["saw"] = Property("string", "Optional: the result you saw."),
            ["artefact"] = Property("string", "Optional: a file, screenshot or output that shows it, by path."),
            ["blockedReason"] = Property("string", "What the task is waiting on. Required for blocked.")
        },
        new List<string> { "goalId", "task", "status" });

    protected override Task<ToolResult> ExecuteInternalAsync(GoalTaskToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        var goalId = GoalToolRunner.Require(parameters.GoalId, "goalId");
        var task = GoalToolRunner.Require(parameters.Task, "task");
        var status = GoalTrackingText.ParseTaskStatus(parameters.Status);

        return GoalToolRunner.RunAsync(Id, parameters.ProjectId, parameters.GoalId, context, mutation: true, (service, caller) =>
        {
            var evidence = GoalTrackingText.ComposeEvidence(parameters.Evidence, parameters.Ran, parameters.Saw, parameters.Artefact ?? parameters.Artifact);
            var change = service.SetTaskStatus(caller, goalId, task, status, parameters.Note, evidence, parameters.BlockedReason);

            var text = new StringBuilder();
            text.AppendLine($"{change.Task.ShortId} is now {change.Task.Status}. Progress: {change.Progress.Describe()}.");
            foreach (var effect in change.SideEffects)
            {
                text.AppendLine("Also: " + GoalText.Clip(effect, 300));
            }

            if (change.GoalReopened)
            {
                text.AppendLine("The goal was finished and is active again because this task was reopened.");
            }

            text.Append(GoalTrackingText.NextLine(change.Progress));
            return new ToolResult { Title = $"{change.Task.ShortId} {change.Task.Status}", Output = GoalText.Bound(text.ToString().TrimEnd()) };
        });
    }
}

public class GoalTaskEditTool : BaseTool<GoalTaskEditToolParameters>
{
    public override string Id => "goal_task_edit";

    public override string Description =>
        "Change the plan of a goal one task at a time: add a task, update its wording or what it depends on, move it, or remove it. Task ids are never reused. A task others depend on cannot be removed until that dependency is removed.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "Only needed in a chat that does not belong to a project, and then only when no goal is named or chosen."),
            ["goalId"] = Property("string", "The goal to change."),
            ["op"] = Property("string", "What to do.", new List<string> { "add", "update", "remove", "move" }),
            ["task"] = Property("string", "The task to update, remove or move, e.g. T3. Not used for add."),
            ["description"] = Property("string", "The task's wording, for add and update."),
            ["after"] = Property("string", "For add and move: the task to place it after. Omit to add at the end, or to move to the front."),
            ["dependsOn"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "For add and update: the tasks that must be finished first, e.g. [\"T1\"]. An empty list clears them.",
                Items = new JsonSchema { Type = "string" }
            }
        },
        new List<string> { "goalId", "op" });

    protected override Task<ToolResult> ExecuteInternalAsync(GoalTaskEditToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        var goalId = GoalToolRunner.Require(parameters.GoalId, "goalId");
        var op = GoalToolRunner.Require(parameters.Op, "op").ToLowerInvariant();

        return GoalToolRunner.RunAsync(Id, parameters.ProjectId, parameters.GoalId, context, mutation: true, (service, caller) =>
        {
            string headline;
            string? focus = null;

            switch (op)
            {
                case "add":
                    var added = service.AddTask(caller, goalId, GoalToolRunner.Require(parameters.Description, "description"), parameters.After, parameters.DependsOn);
                    headline = $"Added {added.ShortId}.";
                    focus = added.ShortId;
                    break;

                case "update":
                    var updated = service.UpdateTask(caller, goalId, GoalToolRunner.Require(parameters.Task, "task"), parameters.Description, parameters.DependsOn);
                    headline = $"Updated {updated.ShortId}.";
                    focus = updated.ShortId;
                    break;

                case "move":
                    var moved = service.MoveTask(caller, goalId, GoalToolRunner.Require(parameters.Task, "task"), parameters.After);
                    headline = $"Moved {moved.ShortId} to position {moved.Ordinal}.";
                    focus = moved.ShortId;
                    break;

                case "remove":
                    var removedRef = GoalToolRunner.Require(parameters.Task, "task");
                    service.RemoveTask(caller, goalId, removedRef);
                    headline = $"Removed {removedRef.ToUpperInvariant()}.";
                    break;

                default:
                    throw new ArgumentException("op must be one of: add, update, remove, move");
            }

            var goal = service.GetGoal(caller, goalId);
            return GoalText.Result("Plan changed", headline + "\n" + GoalTrackingText.DescribeNeighbours(goal, focus), goal);
        });
    }
}

public class GoalCriterionTool : BaseTool<GoalCriterionToolParameters>
{
    public override string Id => "goal_criterion";

    public override string Description =>
        "Record where a success criterion stands, with your evidence. You can mark it met only when it accepts any proof. " +
        "A criterion that needs the human is confirmed by them once, at the final review after goal_complete: attach your evidence with status unverified and carry on - do not ask them about it.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "Only needed in a chat that does not belong to a project, and then only when no goal is named or chosen."),
            ["goalId"] = Property("string", "The goal the criterion belongs to."),
            ["criterion"] = Property("string", "The criterion, e.g. C2."),
            ["status"] = Property("string", "The criterion's status.", GoalTrackingText.CriterionStatusValues),
            ["evidence"] = Property("string", "What shows it, in your own words. Give this, or ran and saw, or both."),
            ["ran"] = Property("string", "Optional: the command you ran or the action you took to verify it."),
            ["saw"] = Property("string", "Optional: the result you saw."),
            ["artefact"] = Property("string", "Optional: a file, screenshot or output that shows it, by path.")
        },
        new List<string> { "goalId", "criterion", "status" });

    protected override Task<ToolResult> ExecuteInternalAsync(GoalCriterionToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        var goalId = GoalToolRunner.Require(parameters.GoalId, "goalId");
        var criterionRef = GoalToolRunner.Require(parameters.Criterion, "criterion");
        var status = GoalTrackingText.ParseCriterionStatus(parameters.Status);
        var evidence = GoalTrackingText.ComposeEvidence(parameters.Evidence, parameters.Ran, parameters.Saw, parameters.Artefact ?? parameters.Artifact);
        if (evidence == null)
        {
            throw new ArgumentException("evidence is required: say what shows it, in evidence or as ran and saw.");
        }

        return GoalToolRunner.RunAsync(Id, parameters.ProjectId, parameters.GoalId, context, mutation: true, (service, caller) =>
        {
            var criterion = service.SetCriterionStatus(caller, goalId, criterionRef, status, evidence);
            var goal = service.GetGoal(caller, goalId);
            var unmet = goal.Criteria.Count(candidate => !candidate.IsSatisfied);
            var forReview = goal.Criteria.Count(candidate => !candidate.IsSatisfied && candidate.RequiredProof != GoalProofKind.Any);

            var line = $"{criterion.ShortId} is {criterion.Status}{(criterion.MetBy.HasValue ? $" (by {criterion.MetBy})" : string.Empty)}. {unmet} of {goal.Criteria.Count} criteria are not yet met";
            line += forReview > 0 ? $", {forReview} of them for the final review." : ".";
            return new ToolResult { Title = $"{criterion.ShortId} {criterion.Status}", Output = line };
        });
    }
}

public class GoalCriterionEditTool : BaseTool<GoalCriterionEditToolParameters>
{
    public override string Id => "goal_criterion_edit";

    public override string Description =>
        "Add, update or remove a success criterion. A criterion can have a checkCommand that proves it, and a requiredProof of any, check or human. " +
        "Changing or removing a criterion the human wrote, or asking for weaker proof on it, is not applied: it is recorded for their approval, and you carry on meanwhile.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "Only needed in a chat that does not belong to a project, and then only when no goal is named or chosen."),
            ["goalId"] = Property("string", "The goal to change."),
            ["op"] = Property("string", "What to do.", new List<string> { "add", "update", "remove" }),
            ["criterion"] = Property("string", "The criterion to update or remove, e.g. C2. Not used for add."),
            ["description"] = Property("string", "The criterion's wording, for add and update."),
            ["checkCommand"] = Property("string", "Optional shell command, run in the goal's working folder, whose success proves the criterion. An empty string removes it."),
            ["requiredProof"] = Property("string", "Optional kind of proof it needs.", new List<string> { "any", "check", "human" })
        },
        new List<string> { "goalId", "op" });

    protected override Task<ToolResult> ExecuteInternalAsync(GoalCriterionEditToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        var goalId = GoalToolRunner.Require(parameters.GoalId, "goalId");
        var op = GoalToolRunner.Require(parameters.Op, "op").ToLowerInvariant();
        GoalProofKind? proof = string.IsNullOrWhiteSpace(parameters.RequiredProof) ? null : GoalTrackingText.ParseProof(parameters.RequiredProof!);

        return GoalToolRunner.RunAsync(Id, parameters.ProjectId, parameters.GoalId, context, mutation: true, (service, caller) =>
        {
            switch (op)
            {
                case "add":
                    var added = service.AddCriterion(caller, goalId, new GoalCriterionDraft
                    {
                        Description = GoalToolRunner.Require(parameters.Description, "description"),
                        CheckCommand = parameters.CheckCommand,
                        RequiredProof = proof
                    });
                    return new ToolResult { Title = $"Added {added.ShortId}", Output = "Added.\n" + GoalTrackingText.CriterionLine(added, full: true) };

                case "update":
                    var command = parameters.CheckCommand == null
                        ? GoalTrackingService.CheckCommandChange.None
                        : GoalTrackingService.CheckCommandChange.To(parameters.CheckCommand);
                    var edit = service.UpdateCriterion(caller, goalId, GoalToolRunner.Require(parameters.Criterion, "criterion"), parameters.Description, command, proof);
                    var shown = edit.Criterion == null ? string.Empty : "\n" + GoalTrackingText.CriterionLine(edit.Criterion, full: true);
                    return new ToolResult { Title = edit.Parked ? "Recorded for approval" : "Criterion updated", Output = GoalText.Bound(edit.Message + shown) };

                case "remove":
                    var removal = service.RemoveCriterion(caller, goalId, GoalToolRunner.Require(parameters.Criterion, "criterion"));
                    return new ToolResult { Title = removal.Parked ? "Recorded for approval" : "Criterion removed", Output = removal.Message };

                default:
                    throw new ArgumentException("op must be one of: add, update, remove");
            }
        });
    }
}

public class GoalCheckTool : BaseTool<GoalCheckToolParameters>
{
    private readonly IGoalCheckRunner? _runner;

    public GoalCheckTool() { }

    public GoalCheckTool(IGoalCheckRunner runner) => _runner = runner ?? throw new ArgumentNullException(nameof(runner));

    public override string Id => "goal_check";

    public override string Description =>
        "Run the check command of one criterion, or of every criterion that has one, in the goal's working folder. A command that exits 0 proves its criterion; anything else does not. " +
        "Run checks after the tasks are finished: any later change to the work makes a passed check stale and it must be run again.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "Only needed in a chat that does not belong to a project, and then only when no goal is named or chosen."),
            ["goalId"] = Property("string", "The goal whose checks to run."),
            ["criterion"] = Property("string", "Optional single criterion, e.g. C2. Omit to run every check the goal has.")
        },
        new List<string> { "goalId" });

    protected override async Task<ToolResult> ExecuteInternalAsync(GoalCheckToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        var goalId = GoalToolRunner.Require(parameters.GoalId, "goalId");
        AutomatonDebug.Log($"{Id}: Entry - session={context.SessionId}, goalId={goalId}, criterion={parameters.Criterion ?? "(all)"}");

        var caller = await GoalProjectScope.ResolveCallerAsync(parameters.ProjectId, context, mutation: true, parameters.GoalId);
        var service = GoalToolServices.Create();

        try
        {
            // A check command is text written earlier and executed now, so it takes exactly the
            // road a shell tool call takes in this chat: asked about in ASK mode, run in
            // full-permission mode. A refusal throws, and nothing runs.
            var outcomes = await service.RunChecksAsync(
                caller,
                goalId,
                parameters.Criterion,
                _runner ?? GoalToolServices.CreateCheckRunner(),
                (command, folder) => AskShellPermissionAsync(context, command, folder),
                context.CancellationToken);

            var goal = service.GetGoal(caller, goalId);
            AutomatonDebug.Log($"{Id}: Exit - {string.Join(", ", outcomes.Select(outcome => $"{outcome.ShortId}={outcome.Result}"))}");
            return new ToolResult
            {
                Title = $"Checks: {outcomes.Count(outcome => outcome.Result == GoalCheckResult.Met)} of {outcomes.Count} passed",
                Output = GoalTrackingText.DescribeChecks(outcomes, goal),
                Metadata = new Dictionary<string, object>
                {
                    ["goalId"] = goalId,
                    ["passed"] = outcomes.Count(outcome => outcome.Result == GoalCheckResult.Met),
                    ["total"] = outcomes.Count
                }
            };
        }
        catch (GoalRuleException ex)
        {
            AutomatonDebug.Log($"{Id}: Exit - refused: {ex.Message}");
            return GoalText.Refused(ex);
        }
        catch (GoalNotFoundException ex)
        {
            AutomatonDebug.LogWarning($"{Id}: Exit - {ex.Message}");
            return new ToolResult { Title = "Goal not found", Output = ex.Message + ". Call goal_status without a goalId to list this project's goals." };
        }
    }

    /// <summary>The same two requests <c>ShellTool</c> makes before it runs a command.</summary>
    private static async Task AskShellPermissionAsync(ToolContext context, string command, string folder)
    {
        if (context.AskPermissionCallback == null)
        {
            return;
        }

        await context.AskPermissionCallback(new PermissionRequest
        {
            Permission = "shell",
            Patterns = new List<string> { command },
            Always = new List<string> { "*" },
            Metadata = new Dictionary<string, object>
            {
                ["command"] = command,
                ["workdir"] = folder,
                ["reason"] = "goal check command"
            }
        }).ConfigureAwait(false);

        await context.AskPermissionCallback(new PermissionRequest
        {
            Permission = "external_directory",
            Patterns = new List<string> { System.IO.Path.Combine(folder, "*") },
            Always = new List<string> { System.IO.Path.Combine(folder, "*") },
            Metadata = new Dictionary<string, object> { ["directory"] = folder }
        }).ConfigureAwait(false);
    }
}

public class GoalNoteTool : BaseTool<GoalNoteToolParameters>
{
    public override string Id => "goal_note";

    public override string Description =>
        "Write to a goal's journal, which outlives this chat: a decision and why, an attempt and what happened, or a plain note. A fresh chat picking this goal up reads it, so record what you would want to be told.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "Only needed in a chat that does not belong to a project, and then only when no goal is named or chosen."),
            ["goalId"] = Property("string", "The goal to write about."),
            ["kind"] = Property("string", "What kind of entry this is.", new List<string> { "note", "decision", "attempt" }),
            ["content"] = Property("string", "The entry. Kept to 2,000 characters."),
            ["task"] = Property("string", "Optional task it is about, e.g. T3.")
        },
        new List<string> { "goalId", "kind", "content" });

    protected override Task<ToolResult> ExecuteInternalAsync(GoalNoteToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        var goalId = GoalToolRunner.Require(parameters.GoalId, "goalId");
        var content = GoalToolRunner.Require(parameters.Content, "content");

        return GoalToolRunner.RunAsync(Id, parameters.ProjectId, parameters.GoalId, context, mutation: true, (service, caller) =>
        {
            var entry = service.AppendJournal(caller, goalId, parameters.Kind, content, parameters.Task);
            return new ToolResult { Title = "Recorded", Output = $"Recorded as {entry.Kind.ToLowerInvariant()} #{entry.Id}." };
        });
    }
}

public class GoalJournalTool : BaseTool<GoalJournalToolParameters>
{
    public override string Id => "goal_journal";

    public override string Description => "Read a goal's journal: the decisions, attempts, notes and status changes recorded so far, oldest first. Use it when picking a goal up.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "Only needed in a chat that does not belong to a project, and then only when no goal is named or chosen."),
            ["goalId"] = Property("string", "The goal whose journal to read."),
            ["max"] = Property("integer", "How many entries, most recent first. Default 15, at most 40."),
            ["before"] = Property("integer", "Optional entry number: show the entries older than this one.")
        },
        new List<string> { "goalId" });

    protected override Task<ToolResult> ExecuteInternalAsync(GoalJournalToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        var goalId = GoalToolRunner.Require(parameters.GoalId, "goalId");
        return GoalToolRunner.RunAsync(Id, parameters.ProjectId, parameters.GoalId, context, mutation: false, (service, caller) =>
        {
            var max = Math.Clamp(parameters.Max ?? 15, 1, 40);
            var entries = service.ReadJournal(caller, goalId, max, parameters.Before);
            service.LinkConversation(caller, goalId);

            if (entries.Count == 0)
            {
                return new ToolResult { Title = "Journal", Output = parameters.Before.HasValue ? "No older entries." : "The journal is empty." };
            }

            var text = new StringBuilder();
            foreach (var entry in entries)
            {
                text.AppendLine($"#{entry.Id} {entry.CreatedAt:yyyy-MM-dd HH:mm} [{entry.Kind.ToLowerInvariant()}, {entry.Author.ToString().ToLowerInvariant()}] {GoalText.Clip(entry.Content, 300)}");
            }

            if (entries.Count == max)
            {
                text.Append($"For older entries call goal_journal with before={entries[0].Id}.");
            }

            return new ToolResult { Title = $"Journal ({entries.Count})", Output = GoalText.Bound(text.ToString().TrimEnd()) };
        });
    }
}

public class GoalCompleteTool : BaseTool<GoalCompleteToolParameters>
{
    public override string Id => "goal_complete";

    public override string Description =>
        "Say that a goal is finished, with a short summary of what was done. If work is outstanding you are told what. " +
        "If only criteria that need the human are left, the goal is handed to them for one review and there is nothing more for you to do on it - do not ask them to confirm anything.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "Only needed in a chat that does not belong to a project, and then only when no goal is named or chosen."),
            ["goalId"] = Property("string", "The goal that is finished."),
            ["summary"] = Property("string", "What was done and anything the human should know, in a few sentences. They read this at the review.")
        },
        new List<string> { "goalId", "summary" });

    protected override Task<ToolResult> ExecuteInternalAsync(GoalCompleteToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        var goalId = GoalToolRunner.Require(parameters.GoalId, "goalId");
        var summary = GoalToolRunner.Require(parameters.Summary, "summary");

        return GoalToolRunner.RunAsync(Id, parameters.ProjectId, parameters.GoalId, context, mutation: true, (service, caller) =>
        {
            var completion = service.RequestCompletion(caller, goalId, summary);
            if (completion.Outcome == GoalCompletionOutcome.Completed)
            {
                return new ToolResult { Title = "Completed", Output = "Completed." };
            }

            return new ToolResult
            {
                Title = "Handed over for review",
                Metadata = new Dictionary<string, object> { ["awaitingReview"] = true },
                Output = GoalText.Bound(
                    "Handed to the human for review. Nothing more to do on this goal.\n" +
                    "For them to confirm: " + string.Join("; ", completion.ForReview) + ".\n" +
                    "Do not ask them to confirm it; they have been told once and will review it when they choose.")
            };
        });
    }
}

/// <summary>
/// How a Director worker says how its run ended (GOALSUPDATE.md 8.2). Offered only to worker
/// conversations. Which goal and which run it speaks for come from the conversation it is
/// called in, never from an argument.
/// </summary>
public class ReportOutcomeTool : BaseTool<ReportOutcomeToolParameters>
{
    public override string Id => GoalTrackingService.ReportOutcomeToolId;

    public override string Description =>
        "Say how your run ended. Always call this last. result=done with a short summary when the goal is finished; " +
        "result=blocked with the one question only the human can answer when you cannot go on without them; result=failed with what went wrong. " +
        "A run that stops without calling this is not counted as finished. Report once: the first report stands.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["result"] = Property("string", "How the run ended.", new List<string> { "done", "failed", "blocked" }),
            ["summary"] = Property("string", "A sentence or two in plain English: what you did, or what went wrong. It is read aloud to the human, so no code and no file listings."),
            ["question"] = Property("string", "Required with result=blocked: the decision you need from the human.")
        },
        new List<string> { "result", "summary" });

    protected override async Task<ToolResult> ExecuteInternalAsync(ReportOutcomeToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        AutomatonDebug.Log($"{Id}: Entry - session={context.SessionId}, agent={context.Agent}, result={parameters.Result}");

        if (!string.Equals(context.Agent, GoalTrackingService.WorkerAgent, StringComparison.OrdinalIgnoreCase))
        {
            AutomatonDebug.LogWarning($"{Id}: Exit - refused, agent '{context.Agent}' is not a Director worker");
            return new ToolResult { Title = "Refused", Output = "Refused: report_outcome is only for a Director worker reporting on its own run." };
        }

        try
        {
            var service = GoalToolServices.Create();
            var status = await Task.Run(() => service.ReportWorkerOutcome(context.SessionId, parameters.Result, parameters.Summary, parameters.Question));
            AutomatonDebug.Log($"{Id}: Exit - {status}");
            return new ToolResult
            {
                Title = "Outcome recorded",
                Output = status == GoalWorkerReportStatus.AlreadyRecorded
                    ? "Already recorded. Stop here."
                    : "Recorded. Stop here: do no further work and call no more tools."
            };
        }
        catch (GoalRuleException ex)
        {
            AutomatonDebug.LogWarning($"{Id}: Exit - refused: {ex.Message}");
            return GoalText.Refused(ex);
        }
    }
}

/// <summary>Text for the tracking tools: one line per thing, bounded, open work first.</summary>
internal static class GoalTrackingText
{
    public const int PageSize = 40;

    public static readonly List<string> TaskStatusValues = new() { "todo", "doing", "done", "blocked", "skipped" };
    public static readonly List<string> CriterionStatusValues = new() { "met", "notmet", "unverified" };

    public static GoalTaskStatus ParseTaskStatus(string? status)
    {
        if (Enum.TryParse<GoalTaskStatus>(status?.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            return parsed;
        }

        throw new ArgumentException($"Invalid status '{status}'. Expected one of: {string.Join(", ", TaskStatusValues)}");
    }

    public static GoalCriterionStatus ParseCriterionStatus(string? status)
    {
        var cleaned = (status ?? string.Empty).Trim().Replace("_", string.Empty).Replace("-", string.Empty).Replace(" ", string.Empty);
        if (Enum.TryParse<GoalCriterionStatus>(cleaned, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            return parsed;
        }

        throw new ArgumentException($"Invalid status '{status}'. Expected one of: {string.Join(", ", CriterionStatusValues)}");
    }

    /// <summary>
    /// Evidence from its parts (GOALSUPDATE.md §24.2): what was run, what was seen and where to
    /// look, one labelled line each, then any evidence in the model's own words. Stored as
    /// one text, so nothing that shows evidence has to change. Null when nothing was given.
    /// </summary>
    public static string? ComposeEvidence(string? evidence, string? ran, string? saw, string? artefact)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(ran))
        {
            lines.Add("Ran: " + ran.Trim());
        }

        if (!string.IsNullOrWhiteSpace(saw))
        {
            lines.Add("Saw: " + saw.Trim());
        }

        if (!string.IsNullOrWhiteSpace(artefact))
        {
            lines.Add("Artefact: " + artefact.Trim());
        }

        if (!string.IsNullOrWhiteSpace(evidence))
        {
            lines.Add(evidence.Trim());
        }

        if (lines.Count == 0)
        {
            return null;
        }

        AutomatonDebug.Log($"GoalTrackingText.ComposeEvidence: ran={!string.IsNullOrWhiteSpace(ran)}, saw={!string.IsNullOrWhiteSpace(saw)}, artefact={!string.IsNullOrWhiteSpace(artefact)}, text={!string.IsNullOrWhiteSpace(evidence)}");
        return string.Join("\n", lines);
    }

    public static GoalProofKind ParseProof(string proof)
    {
        if (Enum.TryParse<GoalProofKind>(proof.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            return parsed;
        }

        throw new ArgumentException($"Invalid requiredProof '{proof}'. Expected one of: any, check, human");
    }

    public static string NextLine(GoalProgress progress)
    {
        if (progress.NextRunnable != null)
        {
            return $"Next runnable: {progress.NextRunnable.ShortId} - {GoalText.Clip(progress.NextRunnable.Description, 120)}";
        }

        if (!string.IsNullOrWhiteSpace(progress.WhyNothingRunnable))
        {
            return $"Nothing else can be started: {GoalText.Clip(progress.WhyNothingRunnable, 300)}";
        }

        return progress.Total > 0 && progress.Done == progress.Total
            ? "Every task is finished. Record where the criteria stand, then call goal_complete."
            : "There are no tasks left to start.";
    }

    /// <summary>
    /// Open work before finished work, so a long finished history never hides what is left,
    /// and a page at a time, so every task stays reachable.
    /// </summary>
    public static List<GoalTask> WorkOrder(TrackedGoal goal)
    {
        return goal.Tasks.Where(task => !task.IsFinished).OrderBy(task => task.Ordinal)
            .Concat(goal.Tasks.Where(task => task.IsFinished).OrderBy(task => task.Ordinal))
            .ToList();
    }

    public static string TaskLine(GoalTask task, int descriptionLength = 300)
    {
        var line = $"  {task.ShortId} {task.Status} - {GoalText.Clip(task.Description, descriptionLength)}";
        if (task.DependsOn.Count > 0) line += $" | after {string.Join(",", task.DependsOn)}";
        if (!string.IsNullOrWhiteSpace(task.ClaimedBy)) line += $" | held by {GoalText.Clip(task.ClaimedBy, 60)}";
        if (task.NeedsReview) line += " | NEEDS REVIEW";
        if (!string.IsNullOrWhiteSpace(task.BlockedReason)) line += $" | blocked: {GoalText.Clip(task.BlockedReason, 200)}";
        if (!string.IsNullOrWhiteSpace(task.Note)) line += $" | note: {GoalText.Clip(task.Note, 200)}";
        return line;
    }

    public static string CriterionLine(GoalCriterion criterion, bool full)
    {
        var proof = criterion.RequiredProof switch
        {
            GoalProofKind.Human => "human, at final review",
            GoalProofKind.Check => "needs check",
            _ => "any proof"
        };
        var state = criterion.IsSatisfied ? $"Met by {criterion.MetBy}" : criterion.Status.ToString();
        var line = $"  {criterion.ShortId} {state} ({proof}) - {GoalText.Clip(criterion.Description, full ? 1000 : 300)}";
        if (full && criterion.HasCheckCommand) line += $"\n    check: {GoalText.Clip(criterion.CheckCommand, 500)}";
        if (!string.IsNullOrWhiteSpace(criterion.Evidence)) line += $"{(full ? "\n    " : " | ")}evidence: {GoalText.Clip(criterion.Evidence, full ? 2000 : 300)}";
        return line;
    }

    public static string Describe(TrackedGoal goal, int offset)
    {
        var progress = GoalProgress.For(goal);
        var ordered = WorkOrder(goal);
        var start = Math.Min(Math.Max(0, offset > 0 ? offset - 1 : 0), ordered.Count);
        var page = ordered.Skip(start).Take(PageSize).ToList();

        var text = new StringBuilder();
        text.AppendLine($"goal: {goal.Id}  \"{GoalText.Clip(goal.Title, 80)}\"");
        text.AppendLine($"status: {goal.Status}   progress: {progress.Describe()}");

        if (start == 0)
        {
            text.AppendLine($"working folder: {GoalText.Clip(goal.WorkingFolder, 200)}");
            if (!string.Equals(GoalText.Clip(goal.Description, 300), GoalText.Clip(goal.Title, 300), StringComparison.Ordinal))
            {
                text.AppendLine($"description: {GoalText.Clip(goal.Description, 300)}");
            }
        }

        text.AppendLine(ordered.Count == 0 ? "tasks: none (no plan yet)" : $"tasks {start + 1}-{start + page.Count} of {ordered.Count}, open ones first:");
        foreach (var task in page)
        {
            text.AppendLine(TaskLine(task));
        }

        var remaining = ordered.Count - start - page.Count;
        if (remaining > 0)
        {
            text.AppendLine($"  +{remaining} more - call goal_status with goalId and offset={start + page.Count + 1}");
        }

        if (start == 0)
        {
            text.AppendLine(goal.Criteria.Count == 0 ? "criteria: none" : "criteria:");
            foreach (var criterion in goal.Criteria.Take(PageSize))
            {
                text.AppendLine(CriterionLine(criterion, full: false));
            }

            foreach (var pending in goal.PendingScopeChanges)
            {
                text.AppendLine($"awaiting human approval: {GoalText.Clip(pending.Describe(), 300)}");
            }
        }

        text.AppendLine(NextLine(progress));
        if (goal.Status == Automaton.Core.Models.GoalStatus.AwaitingReview)
        {
            text.AppendLine("This goal is with the human for review. There is nothing more to do on it.");
        }

        return GoalText.Bound(text.ToString().TrimEnd());
    }

    /// <summary>
    /// One line per requested check, each with the tail of its output. The tails shrink evenly
    /// so that many checks still fit one result; the full evidence stays on the criterion.
    /// </summary>
    public static string DescribeChecks(List<GoalCheckOutcome> outcomes, TrackedGoal goal)
    {
        var tailLines = outcomes.Count <= 1 ? 25 : Math.Max(3, 40 / outcomes.Count);
        var tailChars = Math.Max(200, 4500 / Math.Max(1, outcomes.Count));
        var text = new StringBuilder();

        foreach (var outcome in outcomes)
        {
            var line = $"{outcome.ShortId} {Label(outcome.Result)}";
            if (outcome.ExitCode.HasValue) line += $" (exit {outcome.ExitCode})";
            if (outcome.Result != GoalCheckResult.NotRun) line += $" in {outcome.Duration.TotalSeconds:0.0}s";
            line += $" - {GoalText.Clip(outcome.Description, 100)}";
            text.AppendLine(line);
            text.AppendLine($"  command: {GoalText.Clip(outcome.Command, 200)}");
            if (!string.IsNullOrWhiteSpace(outcome.Explanation))
            {
                text.AppendLine($"  {GoalText.Clip(outcome.Explanation, 300)}");
            }

            if (outcome.Result == GoalCheckResult.Met || string.IsNullOrWhiteSpace(outcome.EvidenceTail))
            {
                continue;
            }

            var lines = outcome.EvidenceTail.Split('\n');
            var shown = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - tailLines)).Select(item => "  | " + item.TrimEnd()));
            if (shown.Length > tailChars)
            {
                shown = "  | …" + shown.Substring(shown.Length - tailChars);
            }

            text.AppendLine(shown);
        }

        var stale = outcomes.Where(outcome => outcome.Result == GoalCheckResult.Discarded).Select(outcome => outcome.ShortId).ToList();
        if (stale.Count > 0)
        {
            text.AppendLine($"Run {string.Join(", ", stale)} again: the work changed underneath {(stale.Count == 1 ? "it" : "them")}.");
        }

        var unmet = goal.Criteria.Count(criterion => !criterion.IsSatisfied);
        text.Append(unmet == 0 ? "Every criterion is now met." : $"{unmet} of {goal.Criteria.Count} criteria are not yet met. Full output of a check: goal_status with item.");
        return GoalText.Bound(text.ToString());
    }

    private static string Label(GoalCheckResult result)
    {
        return result switch
        {
            GoalCheckResult.Met => "PASSED",
            GoalCheckResult.NotMet => "FAILED",
            GoalCheckResult.TimedOut => "TIMED OUT",
            GoalCheckResult.Cancelled => "CANCELLED",
            GoalCheckResult.Discarded => "DISCARDED",
            _ => "NOT RUN"
        };
    }

    /// <summary>One task or criterion, in full.</summary>
    public static string DescribeItem(TrackedGoal goal, string item)
    {
        var wanted = item.Trim();
        var task = goal.Tasks.FirstOrDefault(candidate => string.Equals(candidate.ShortId, wanted, StringComparison.OrdinalIgnoreCase) || string.Equals(candidate.Id, wanted, StringComparison.OrdinalIgnoreCase));
        if (task != null)
        {
            var text = new StringBuilder();
            text.AppendLine(TaskLine(task, 2000).TrimStart());
            if (!string.IsNullOrWhiteSpace(task.Evidence))
            {
                text.AppendLine($"evidence ({task.EvidenceBy ?? "unknown"}): {GoalText.Clip(task.Evidence, 2000)}");
            }

            return GoalText.Bound(text.ToString().TrimEnd(), 4000);
        }

        var criterion = goal.Criteria.FirstOrDefault(candidate => string.Equals(candidate.ShortId, wanted, StringComparison.OrdinalIgnoreCase) || string.Equals(candidate.Id, wanted, StringComparison.OrdinalIgnoreCase));
        if (criterion != null)
        {
            return GoalText.Bound(CriterionLine(criterion, full: true).TrimStart(), 4000);
        }

        throw new GoalRuleException($"There is no task or criterion {wanted} in this goal.");
    }

    /// <summary>The changed task with the one before and after it, which is enough to see where it landed.</summary>
    public static string DescribeNeighbours(TrackedGoal goal, string? focusShortId)
    {
        var ordered = goal.Tasks.OrderBy(task => task.Ordinal).ToList();
        if (ordered.Count == 0)
        {
            return "The goal has no tasks now.";
        }

        var index = focusShortId == null ? -1 : ordered.FindIndex(task => string.Equals(task.ShortId, focusShortId, StringComparison.OrdinalIgnoreCase));
        var shown = index < 0 ? ordered.Take(5).ToList() : ordered.Skip(Math.Max(0, index - 1)).Take(3).ToList();

        var text = new StringBuilder();
        text.AppendLine($"{ordered.Count} task(s) in the plan. {(index < 0 ? "First ones" : "Around it")}:");
        foreach (var task in shown)
        {
            text.AppendLine(TaskLine(task, 160));
        }

        return text.ToString().TrimEnd();
    }
}
