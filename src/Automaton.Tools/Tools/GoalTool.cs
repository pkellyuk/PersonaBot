using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services;
using Automaton.Core.Services.Goals;
using Automaton.Tools.Models;
using CoreGoalStatus = Automaton.Core.Models.GoalStatus;

namespace Automaton.Tools.Tools;

// The four goal tools as they were named before the goals update (GOALSUPDATE.md §6.4).
// They stay registered because a chat's tool list is fixed when the chat is created, but
// everything they do now goes through GoalTrackingService: the project boundary, the
// completion gate and the proof rules apply to them like any other caller.

public class SetGoalsTool : BaseTool<SetGoalsToolParameters>
{
    private static readonly JsonSchema MilestoneSchema = GoalSchemas.CreateMilestoneSchema();
    private static readonly JsonSchema CriterionSchema = GoalSchemas.CreateCriterionSchema();
    private static readonly JsonSchema DownloadedDocSchema = GoalSchemas.CreateDownloadedDocSchema();

    public override string Id => "set_goals";

    public override string Description =>
        "Create a new project goal. Every goal must include the exact projectId for the current project and a working folder. " +
        "Give the work as milestones, each with its own steps: the steps become tasks placed before their milestone, and the milestone cannot be finished until they are. Use plan only for a goal without milestones. " +
        "Success criteria are confirmed by the human at a final review, unless a criterion has a checkCommand that proves it or says requiredProof any.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "The exact project ID this goal belongs to. In a project chat, use the current Project ID from context rather than guessing from the project name."),
            ["description"] = Property("string", "High-level description of the project goal"),
            ["workingFolder"] = Property("string", "Directory path where work for this goal should happen"),
            ["downloadedDocs"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Documentation and code samples fetched for this goal and stored relative to the workingFolder",
                Items = DownloadedDocSchema
            },
            ["successCriteria"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "What must be true for the goal to be complete. Give a checkCommand to any criterion a shell command can prove.",
                Items = CriterionSchema
            },
            ["milestones"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Optional milestones, each with the steps that make it up",
                Items = MilestoneSchema
            },
            ["plan"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Optional steps for a goal without milestones. With milestones, put the steps inside them instead: plan steps are added at the end and not linked to any milestone.",
                Items = new JsonSchema { Type = "string" }
            }
        },
        new List<string> { "projectId", "description", "workingFolder" });

    protected override async Task<ToolResult> ExecuteInternalAsync(SetGoalsToolParameters parameters, ToolContext context)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        AutomatonDebug.Log($"SetGoalsTool.ExecuteInternalAsync: Entry - description={GoalText.Clip(parameters.Description, 50)}");

        if (string.IsNullOrWhiteSpace(parameters.Description))
        {
            throw new ArgumentException("description is required");
        }

        var workingFolder = GoalSchemas.RequireWorkingFolder(parameters.WorkingFolder);
        var docs = GoalSchemas.NormalizeDownloadedDocs(parameters.DownloadedDocs);
        var caller = await GoalProjectScope.ResolveCallerAsync(parameters.ProjectId, context, mutation: true);

        try
        {
            var service = GoalToolServices.Create();
            var goal = await Task.Run(() => service.CreateGoal(caller, new GoalDraft
            {
                Description = parameters.Description.Trim(),
                WorkingFolder = workingFolder,
                DownloadedDocsJson = JsonSerializer.Serialize(docs),
                Status = CoreGoalStatus.Active,
                Tasks = GoalSchemas.ToTaskDrafts(parameters.Milestones, parameters.Plan),
                Criteria = GoalSchemas.ToCriterionDrafts(parameters.SuccessCriteria)
            }));

            AutomatonDebug.Log($"SetGoalsTool.ExecuteInternalAsync: Exit - goalId={goal.Id}, tasks={goal.Tasks.Count}, criteria={goal.Criteria.Count}");
            var created = "Created goal." + GoalSchemas.UnlinkedPlanNote(parameters.Milestones, parameters.Plan);
            return GoalText.Result("Goal created", created + "\n" + GoalText.Describe(service, goal), goal);
        }
        catch (GoalRuleException ex)
        {
            AutomatonDebug.LogWarning($"SetGoalsTool.ExecuteInternalAsync: Exit - refused: {ex.Message}");
            return GoalText.Refused(ex);
        }
    }
}

public class GetGoalsTool : BaseTool<GetGoalsToolParameters>
{
    public override string Id => "get_goals";

    public override string Description => "Read the goals of a project. Without goalId it lists each goal's id, status and progress; with goalId it shows that goal's tasks and criteria. In a project chat, use the exact current projectId from context.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "The exact project ID to get goals for"),
            ["goalId"] = Property("string", "Optional specific goal ID to retrieve"),
            ["status"] = Property("string", "Optional status filter", GoalSchemas.StatusValues)
        },
        new List<string> { "projectId" });

    protected override async Task<ToolResult> ExecuteInternalAsync(GetGoalsToolParameters parameters, ToolContext context)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        AutomatonDebug.Log($"GetGoalsTool.ExecuteInternalAsync: Entry - goalId={parameters.GoalId ?? "(all)"}, status={parameters.Status ?? "(any)"}");

        var caller = await GoalProjectScope.ResolveCallerAsync(parameters.ProjectId, context, mutation: false, parameters.GoalId);
        var service = GoalToolServices.Create();

        try
        {
            if (!string.IsNullOrWhiteSpace(parameters.GoalId))
            {
                var goal = await Task.Run(() =>
                {
                    var found = service.GetGoal(caller, parameters.GoalId!.Trim());
                    service.LinkConversation(caller, found.Id);
                    return found;
                });

                AutomatonDebug.Log($"GetGoalsTool.ExecuteInternalAsync: Exit - one goal, {goal.Tasks.Count} task(s)");
                return GoalText.Result("Found 1 goal(s)", GoalText.Describe(service, goal), goal);
            }

            CoreGoalStatus? filter = string.IsNullOrWhiteSpace(parameters.Status) ? null : GoalSchemas.ParseStatus(parameters.Status!);
            var headers = await Task.Run(() => service.ListGoals(caller, filter));
            var ordered = headers.OrderByDescending(header => header.Goal.UpdatedAt).ToList();

            AutomatonDebug.Log($"GetGoalsTool.ExecuteInternalAsync: Exit - {ordered.Count} goal(s)");
            return new ToolResult
            {
                Title = ordered.Count == 0 ? "No goals found" : $"Found {ordered.Count} goal(s)",
                Output = GoalText.DescribeList(ordered),
                Metadata = new Dictionary<string, object>
                {
                    ["count"] = ordered.Count,
                    ["filePath"] = GoalToolServices.Create().DatabasePath
                }
            };
        }
        catch (GoalNotFoundException ex)
        {
            AutomatonDebug.LogWarning($"GetGoalsTool.ExecuteInternalAsync: Exit - {ex.Message}");
            return new ToolResult { Title = "No goals found", Output = ex.Message };
        }
    }
}

public class UpdateGoalsTool : BaseTool<UpdateGoalsToolParameters>
{
    private static readonly JsonSchema MilestoneSchema = GoalSchemas.CreateMilestoneSchema();
    private static readonly JsonSchema CriterionSchema = GoalSchemas.CreateCriterionSchema();
    private static readonly JsonSchema DownloadedDocSchema = GoalSchemas.CreateDownloadedDocSchema();

    public override string Id => "update_goals";

    public override string Description => "Update an existing goal by ID. Setting status to completed asks for completion: it is refused while work is outstanding, and criteria that need the human are handed to them for one final review - do not ask them to confirm criteria yourself. The plan can be replaced only before any task has progress.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "The project ID the goal belongs to"),
            ["goalId"] = Property("string", "ID of the goal to update"),
            ["description"] = Property("string", "Optional replacement description"),
            ["workingFolder"] = Property("string", "Optional replacement working folder"),
            ["downloadedDocs"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Optional replacement list of fetched docs and code samples stored relative to the workingFolder",
                Items = DownloadedDocSchema
            },
            ["successCriteria"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Optional replacement list of success criteria. One whose description is unchanged keeps its status; a changed checkCommand or requiredProof on it is applied.",
                Items = CriterionSchema
            },
            ["milestones"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Optional replacement list of milestones, each with its steps",
                Items = MilestoneSchema
            },
            ["plan"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Optional replacement steps for a goal without milestones",
                Items = new JsonSchema { Type = "string" }
            },
            ["status"] = Property("string", "Optional new status", GoalSchemas.StatusValues)
        },
        new List<string> { "projectId", "goalId" });

    protected override async Task<ToolResult> ExecuteInternalAsync(UpdateGoalsToolParameters parameters, ToolContext context)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        if (string.IsNullOrWhiteSpace(parameters.GoalId))
        {
            throw new ArgumentException("goalId is required");
        }

        AutomatonDebug.Log($"UpdateGoalsTool.ExecuteInternalAsync: Entry - goalId={parameters.GoalId}, status={parameters.Status ?? "(unchanged)"}");

        var caller = await GoalProjectScope.ResolveCallerAsync(parameters.ProjectId, context, mutation: true, parameters.GoalId);
        var goalId = parameters.GoalId.Trim();
        var service = GoalToolServices.Create();
        var notes = new List<string>();

        try
        {
            await Task.Run(() =>
            {
                var changes = new GoalFieldChanges
                {
                    Description = parameters.Description,
                    WorkingFolder = parameters.WorkingFolder == null ? null : GoalSchemas.RequireWorkingFolder(parameters.WorkingFolder),
                    DownloadedDocsJson = parameters.DownloadedDocs == null ? null : JsonSerializer.Serialize(GoalSchemas.NormalizeDownloadedDocs(parameters.DownloadedDocs))
                };
                service.UpdateGoalFields(caller, goalId, changes);

                if (parameters.Milestones != null || parameters.Plan != null)
                {
                    var tasks = service.ReplaceTaskList(caller, goalId, GoalSchemas.ToTaskDrafts(parameters.Milestones, parameters.Plan));
                    notes.Add($"Task list replaced: {tasks.Count} task(s)." + GoalSchemas.UnlinkedPlanNote(parameters.Milestones, parameters.Plan));
                }

                if (parameters.SuccessCriteria != null)
                {
                    var outcome = service.ReplaceCriteriaByDescription(caller, goalId, GoalSchemas.ToCriterionDrafts(parameters.SuccessCriteria));
                    if (outcome.Count > 0)
                    {
                        notes.Add("Criteria: " + string.Join("; ", outcome) + ".");
                    }
                }

                if (parameters.Status == null)
                {
                    return;
                }

                var status = GoalSchemas.ParseStatus(parameters.Status);
                if (status != CoreGoalStatus.Completed)
                {
                    service.SetGoalStatus(caller, goalId, status);
                    return;
                }

                var completion = service.RequestCompletion(caller, goalId, parameters.Description);
                notes.Add(completion.Outcome == GoalCompletionOutcome.Completed
                    ? "The goal is completed."
                    : "Handed to the human for review: " + string.Join("; ", completion.ForReview) + ". There is nothing more to do on this goal; do not ask them to confirm it.");
            });

            var goal = await Task.Run(() => service.GetGoal(caller, goalId));
            AutomatonDebug.Log($"UpdateGoalsTool.ExecuteInternalAsync: Exit - goalId={goal.Id}, status={goal.Status}, notes={notes.Count}");
            var prefix = notes.Count == 0 ? "Updated goal." : "Updated goal. " + string.Join(" ", notes);
            return GoalText.Result("Goal updated", prefix + "\n" + GoalText.Describe(service, goal), goal);
        }
        catch (GoalRuleException ex)
        {
            AutomatonDebug.LogWarning($"UpdateGoalsTool.ExecuteInternalAsync: Exit - refused: {ex.Message}");
            return GoalText.Refused(ex, notes);
        }
        catch (GoalNotFoundException ex)
        {
            throw new InvalidOperationException(ex.Message);
        }
    }
}

public class DeleteGoalsTool : BaseTool<DeleteGoalsToolParameters>
{
    public override string Id => "delete_goals";

    public override string Description => "Delete an existing goal by ID.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = Property("string", "The project ID the goal belongs to"),
            ["goalId"] = Property("string", "ID of the goal to delete")
        },
        new List<string> { "projectId", "goalId" });

    protected override async Task<ToolResult> ExecuteInternalAsync(DeleteGoalsToolParameters parameters, ToolContext context)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        if (string.IsNullOrWhiteSpace(parameters.GoalId))
        {
            throw new ArgumentException("goalId is required");
        }

        AutomatonDebug.Log($"DeleteGoalsTool.ExecuteInternalAsync: Entry - goalId={parameters.GoalId}");

        var caller = await GoalProjectScope.ResolveCallerAsync(parameters.ProjectId, context, mutation: true, parameters.GoalId);
        var service = GoalToolServices.Create();

        try
        {
            var goal = await Task.Run(() =>
            {
                var found = service.GetGoal(caller, parameters.GoalId.Trim());
                service.DeleteGoal(caller, found.Id);
                return found;
            });

            AutomatonDebug.Log($"DeleteGoalsTool.ExecuteInternalAsync: Exit - deleted {goal.Id}");
            return new ToolResult
            {
                Title = "Goal deleted",
                Output = $"Deleted goal {goal.Id} \"{GoalText.Clip(goal.Title, 80)}\" with its {goal.Tasks.Count} task(s) and {goal.Criteria.Count} criteria.",
                Metadata = new Dictionary<string, object>
                {
                    ["goalId"] = goal.Id,
                    ["status"] = goal.Status.ToString(),
                    ["filePath"] = GoalToolServices.Create().DatabasePath
                }
            };
        }
        catch (GoalNotFoundException ex)
        {
            throw new InvalidOperationException(ex.Message);
        }
    }
}

/// <summary>
/// The list-shaped view of a project's goals that the desktop Goals view and the CLI were
/// written against: load the list, change it in memory, save the list.
///
/// It is kept, and kept behaving, on top of <see cref="GoalTrackingService"/>
/// (GOALSUPDATE.md §5.2). The old implementation rewrote every row and deleted every row
/// missing from the list, so two writers could erase each other's goals. This one remembers
/// what it loaded: it writes only fields that changed, deletes only goals it loaded itself,
/// and sends a change to Completed through the completion gate.
/// </summary>
public sealed class GoalStore
{
    private readonly GoalTrackingService _service;
    private readonly GoalCaller _caller;
    private readonly object _snapshotLock = new();
    private Dictionary<string, ProjectGoal> _snapshot = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates a GoalStore for a project's goals. Its callers are the two human surfaces, so
    /// it acts as the human unless told otherwise.
    /// </summary>
    public GoalStore(string projectId, GoalCaller? caller = null, GoalTrackingService? service = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new ArgumentException("projectId is required", nameof(projectId));
        }

        ProjectId = projectId;
        _caller = caller ?? GoalCaller.ForHuman(projectId);
        _service = service ?? GoalToolServices.Create();
    }

    public string ProjectId { get; }

    public static GoalStore ForProject(string workingDirectory, string projectId)
    {
        return new GoalStore(projectId);
    }

    public Task<List<ProjectGoal>> LoadGoalsAsync()
    {
        return Task.Run(() =>
        {
            AutomatonDebug.Log($"GoalStore.LoadGoalsAsync: Entry - projectId={ProjectId}");

            var unmigrated = _service.GoalsThatCouldNotMigrate;
            var goals = _service.ListGoals(_caller)
                .Select(header => ProjectGoal.From(header, unmigrated.Contains(header.Goal.Id)))
                .OrderByDescending(goal => goal.UpdatedAt)
                .ToList();

            lock (_snapshotLock)
            {
                _snapshot = goals.ToDictionary(goal => goal.Id, goal => goal.Clone(), StringComparer.OrdinalIgnoreCase);
            }

            AutomatonDebug.Log($"GoalStore.LoadGoalsAsync: Exit - {goals.Count} goal(s)");
            return goals;
        });
    }

    public Task SaveGoalsAsync(List<ProjectGoal> goals)
    {
        if (goals == null)
        {
            throw new ArgumentNullException(nameof(goals));
        }

        return Task.Run(() =>
        {
            Dictionary<string, ProjectGoal> snapshot;
            lock (_snapshotLock)
            {
                snapshot = _snapshot;
            }

            AutomatonDebug.Log($"GoalStore.SaveGoalsAsync: Entry - projectId={ProjectId}, goals={goals.Count}, loaded={snapshot.Count}");

            var inserted = 0;
            var updated = 0;
            var deleted = 0;
            var presentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var goal in goals)
            {
                if (goal == null)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(goal.Id))
                {
                    goal.Id = Guid.NewGuid().ToString();
                }

                presentIds.Add(goal.Id);

                if (!snapshot.TryGetValue(goal.Id, out var loaded))
                {
                    Insert(goal);
                    inserted++;
                    continue;
                }

                if (Update(goal, loaded))
                {
                    updated++;
                }
            }

            // Only goals this instance loaded are ever deleted. A goal another writer created
            // a moment ago is not in the snapshot, so its absence from the list means nothing.
            foreach (var loadedId in snapshot.Keys.Where(id => !presentIds.Contains(id)).ToList())
            {
                try
                {
                    _service.DeleteGoal(_caller, loadedId);
                    deleted++;
                    AutomatonDebug.Log($"GoalStore.SaveGoalsAsync: deleted {loadedId} (was in the load snapshot, absent from the saved list)");
                }
                catch (GoalNotFoundException)
                {
                    AutomatonDebug.Log($"GoalStore.SaveGoalsAsync: {loadedId} had already been deleted by someone else");
                }
            }

            AutomatonDebug.Log($"GoalStore.SaveGoalsAsync: Exit - inserted={inserted}, updated={updated}, deleted={deleted}");
        });
    }

    private void Insert(ProjectGoal goal)
    {
        var wantsCompleted = goal.Status == GoalStatus.Completed;
        var created = _service.CreateGoal(_caller, new GoalDraft
        {
            Id = goal.Id,
            Description = goal.Description,
            WorkingFolder = goal.WorkingFolder ?? string.Empty,
            DownloadedDocsJson = JsonSerializer.Serialize(goal.DownloadedDocs ?? new List<GoalDownloadedDoc>()),
            Status = wantsCompleted || goal.Status == GoalStatus.AwaitingReview ? CoreGoalStatus.Active : (CoreGoalStatus)(int)goal.Status,
            CreatedAt = goal.CreatedAt == default ? null : goal.CreatedAt,
            Tasks = GoalSchemas.ToTaskDrafts(goal.Milestones, goal.Plan),
            Criteria = (goal.SuccessCriteria ?? new List<string>())
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .Select(text => new GoalCriterionDraft { Description = text })
                .ToList()
        });

        AutomatonDebug.Log($"GoalStore.Insert: created {created.Id} with {created.Tasks.Count} task(s), {created.Criteria.Count} criteria");

        if (wantsCompleted)
        {
            _service.RequestCompletion(_caller, created.Id, null);
        }
    }

    /// <summary>
    /// Writes the fields that differ from what was loaded. When the goal has moved on since,
    /// a changed field whose stored value is still what was loaded is applied, and one whose
    /// stored value has also changed is a real conflict: never guessed at, never overwritten.
    /// </summary>
    private bool Update(ProjectGoal goal, ProjectGoal loaded)
    {
        var descriptionChanged = !string.Equals(goal.Description, loaded.Description, StringComparison.Ordinal);
        var folderChanged = !string.Equals(goal.WorkingFolder ?? string.Empty, loaded.WorkingFolder ?? string.Empty, StringComparison.Ordinal);
        var docsJson = JsonSerializer.Serialize(goal.DownloadedDocs ?? new List<GoalDownloadedDoc>());
        var docsChanged = !string.Equals(docsJson, JsonSerializer.Serialize(loaded.DownloadedDocs ?? new List<GoalDownloadedDoc>()), StringComparison.Ordinal);
        var statusChanged = goal.Status != loaded.Status;
        var planChanged = !Same(goal.Plan, loaded.Plan);
        var criteriaChanged = !Same(goal.SuccessCriteria, loaded.SuccessCriteria);
        var newMilestones = goal.Milestones != null && goal.Milestones.Count > 0;

        if (!descriptionChanged && !folderChanged && !docsChanged && !statusChanged && !planChanged && !criteriaChanged && !newMilestones)
        {
            return false;
        }

        TrackedGoal current;
        try
        {
            current = _service.GetGoal(_caller, goal.Id);
        }
        catch (GoalNotFoundException)
        {
            throw new GoalConflictException($"Goal \"{GoalText.Clip(loaded.Description, 60)}\" was deleted by someone else while you were editing it.");
        }

        if (current.Revision != loaded.Revision)
        {
            var stored = ProjectGoal.From(new GoalHeader { Goal = current, Progress = GoalProgress.For(current) }, false);
            var conflicts = new List<string>();
            if (descriptionChanged && !string.Equals(stored.Description, loaded.Description, StringComparison.Ordinal)) conflicts.Add("description");
            if (folderChanged && !string.Equals(stored.WorkingFolder, loaded.WorkingFolder, StringComparison.Ordinal)) conflicts.Add("working folder");
            if (statusChanged && stored.Status != loaded.Status) conflicts.Add("status");
            if (planChanged && !Same(stored.Plan, loaded.Plan)) conflicts.Add("plan");
            if (criteriaChanged && !Same(stored.SuccessCriteria, loaded.SuccessCriteria)) conflicts.Add("success criteria");

            if (conflicts.Count > 0)
            {
                AutomatonDebug.LogWarning($"GoalStore.Update: conflict on {goal.Id} - [{string.Join(", ", conflicts)}] changed by someone else since revision {loaded.Revision}");
                throw new GoalConflictException($"Goal \"{GoalText.Clip(loaded.Description, 60)}\" was changed by someone else: its {string.Join(" and ", conflicts)} {(conflicts.Count == 1 ? "is" : "are")} no longer what you loaded. Reload and make the change again.");
            }

            AutomatonDebug.Log($"GoalStore.Update: {goal.Id} moved from revision {loaded.Revision} to {current.Revision}, but not in the fields being saved - merging");
        }

        var written = new List<string>();
        if (descriptionChanged || folderChanged || docsChanged)
        {
            _service.UpdateGoalFields(_caller, goal.Id, new GoalFieldChanges
            {
                Description = descriptionChanged ? goal.Description : null,
                WorkingFolder = folderChanged ? goal.WorkingFolder ?? string.Empty : null,
                DownloadedDocsJson = docsChanged ? docsJson : null
            });
            written.Add("fields");
        }

        if (planChanged)
        {
            MergePlan(goal, current);
            written.Add("plan");
        }

        if (newMilestones)
        {
            // Added one at a time, so a draft's links by position become the ids its
            // prerequisites were given as they were added.
            var drafts = GoalSchemas.ToTaskDrafts(goal.Milestones, null);
            var addedByDraft = new Dictionary<int, string>();
            for (var index = 0; index < drafts.Count; index++)
            {
                var dependsOn = drafts[index].DependsOnDrafts
                    .Where(addedByDraft.ContainsKey)
                    .Select(position => addedByDraft[position])
                    .ToList();
                addedByDraft[index] = _service.AddTask(_caller, goal.Id, drafts[index].Description, null, dependsOn).ShortId;
            }

            written.Add("milestones");
        }

        if (criteriaChanged)
        {
            _service.ReplaceCriteriaByDescription(_caller, goal.Id, goal.SuccessCriteria ?? new List<string>());
            written.Add("criteria");
        }

        if (statusChanged)
        {
            if (goal.Status == GoalStatus.AwaitingReview)
            {
                throw new GoalRuleException("A goal is handed over for review by asking to complete it, not by setting that status.");
            }

            // Completed goes through the gate; a refusal names what is outstanding.
            _service.SetGoalStatus(_caller, goal.Id, (CoreGoalStatus)(int)goal.Status);
            written.Add("status");
        }

        AutomatonDebug.Log($"GoalStore.Update: {goal.Id} wrote [{string.Join(", ", written)}]");
        return true;
    }

    /// <summary>
    /// A plan edited as a list of strings, applied without losing progress: steps whose text
    /// is unchanged keep their task and its status, new text becomes a new task, and text
    /// that has gone removes its task.
    /// </summary>
    private void MergePlan(ProjectGoal goal, TrackedGoal current)
    {
        _service.MergeTaskDescriptions(_caller, goal.Id, goal.Plan ?? new List<string>());
    }

    private static bool Same(List<string>? left, List<string>? right)
    {
        return (left ?? new List<string>()).SequenceEqual(right ?? new List<string>(), StringComparer.Ordinal);
    }
}

internal static class GoalSchemas
{
    public static readonly List<string> StatusValues = new() { "backlog", "active", "completed", "blocked", "cancelled" };

    public static string RequireWorkingFolder(string? workingFolder)
    {
        var normalized = workingFolder?.Trim();
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            return normalized;
        }

        throw new ArgumentException("workingFolder is required. Ask the user for the working folder instead of guessing.");
    }

    /// <summary>
    /// Milestones, then plan steps, as one ordered task list. A milestone's own criteria ride
    /// along as a bulleted tail, and its dependsOn ids are mapped to the ShortIds the tasks
    /// will get (T1, T2… in order, which holds for a list created in one go).
    /// </summary>
    public static List<GoalTaskDraft> ToTaskDrafts(List<GoalMilestone>? milestones, List<string>? plan)
    {
        var legacy = (milestones ?? new List<GoalMilestone>())
            .Where(milestone => milestone != null)
            .Select(milestone => new LegacyMilestone
            {
                Id = milestone.Id,
                Description = milestone.Description,
                Criteria = milestone.Criteria,
                DependsOn = milestone.DependsOn,
                Steps = milestone.Steps
            });

        return GoalTrackingService.ToTaskDrafts(legacy, plan);
    }

    /// <summary>
    /// A line for the tool result when plan steps were given beside milestones that have no
    /// steps of their own: they are tasks, but nothing ties them to a milestone. Empty otherwise.
    /// </summary>
    public static string UnlinkedPlanNote(List<GoalMilestone>? milestones, List<string>? plan)
    {
        var milestoneCount = (milestones ?? new List<GoalMilestone>()).Count(milestone => milestone != null && !string.IsNullOrWhiteSpace(milestone.Description));
        var planCount = (plan ?? new List<string>()).Count(step => !string.IsNullOrWhiteSpace(step));
        if (milestoneCount == 0 || planCount == 0)
        {
            return string.Empty;
        }

        AutomatonDebug.Log($"GoalSchemas.UnlinkedPlanNote: {planCount} plan step(s) given beside {milestoneCount} milestone(s) - added unlinked");
        return $" The {planCount} plan step(s) were added after the milestones and are not linked to any of them. Next time, give each milestone its own steps so that it waits for them.";
    }

    /// <summary>Criteria as the tools take them, as drafts. An unknown requiredProof is refused.</summary>
    public static List<GoalCriterionDraft> ToCriterionDrafts(List<GoalCriterionInput>? inputs)
    {
        var drafts = new List<GoalCriterionDraft>();
        foreach (var input in inputs ?? new List<GoalCriterionInput>())
        {
            if (input == null || string.IsNullOrWhiteSpace(input.Description))
            {
                continue;
            }

            drafts.Add(new GoalCriterionDraft
            {
                Description = input.Description.Trim(),
                CheckCommand = string.IsNullOrWhiteSpace(input.CheckCommand) ? null : input.CheckCommand.Trim(),
                RequiredProof = string.IsNullOrWhiteSpace(input.RequiredProof) ? null : GoalTrackingText.ParseProof(input.RequiredProof!)
            });
        }

        AutomatonDebug.Log($"GoalSchemas.ToCriterionDrafts: {drafts.Count} criteria, {drafts.Count(draft => draft.CheckCommand != null)} with a check command");
        return drafts;
    }

    public static JsonSchema CreateCriterionSchema()
    {
        return new JsonSchema
        {
            Type = "object",
            Properties = new Dictionary<string, JsonSchemaProperty>
            {
                ["description"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "What must be true"
                },
                ["checkCommand"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "Optional shell command, run in the working folder, whose exit code 0 proves the criterion. A criterion with one is proven by running it, not by the human."
                },
                ["requiredProof"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "Optional. check (its command must pass), human (confirmed at the final review, the default without a command) or any (your evidence is enough).",
                    Enum = new List<string> { "any", "check", "human" }
                }
            },
            Required = new List<string> { "description" },
            AdditionalProperties = false
        };
    }

    public static JsonSchema CreateDownloadedDocSchema()
    {
        return new JsonSchema
        {
            Type = "object",
            Properties = new Dictionary<string, JsonSchemaProperty>
            {
                ["id"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "Unique identifier for this downloaded document record"
                },
                ["title"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "Short title for the documentation item"
                },
                ["sourceUrl"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "Source URL fetched with webfetch"
                },
                ["relativePath"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "Path relative to the goal's workingFolder where the fetched document was stored"
                },
                ["contentType"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "Optional content type returned by the source"
                },
                ["summary"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "Optional short summary of why this doc matters for the goal"
                },
                ["fetchedAt"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "Optional ISO-8601 timestamp for when the doc was fetched"
                }
            },
            Required = new List<string> { "sourceUrl", "relativePath" },
            AdditionalProperties = false
        };
    }

    public static JsonSchema CreateMilestoneSchema()
    {
        return new JsonSchema
        {
            Type = "object",
            Properties = new Dictionary<string, JsonSchemaProperty>
            {
                ["id"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "Unique identifier for the milestone"
                },
                ["description"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "Description of what needs to be achieved in this milestone"
                },
                ["criteria"] = new JsonSchemaProperty
                {
                    Type = "array",
                    Description = "List of criteria for completing this milestone",
                    Items = new JsonSchema { Type = "string" }
                },
                ["dependsOn"] = new JsonSchemaProperty
                {
                    Type = "array",
                    Description = "List of milestone IDs that must be completed before this one",
                    Items = new JsonSchema { Type = "string" }
                },
                ["steps"] = new JsonSchemaProperty
                {
                    Type = "array",
                    Description = "The steps that make up this milestone, in order. Each becomes a task before the milestone, which cannot be finished until they are.",
                    Items = new JsonSchema { Type = "string" }
                }
            },
            Required = new List<string> { "description" },
            AdditionalProperties = false
        };
    }

    public static List<GoalDownloadedDoc> NormalizeDownloadedDocs(List<GoalDownloadedDoc>? downloadedDocs)
    {
        if (downloadedDocs == null)
        {
            return new List<GoalDownloadedDoc>();
        }

        return downloadedDocs.Select(doc => new GoalDownloadedDoc
        {
            Id = string.IsNullOrWhiteSpace(doc.Id) ? Guid.NewGuid().ToString() : doc.Id,
            Title = doc.Title?.Trim() ?? string.Empty,
            SourceUrl = doc.SourceUrl?.Trim() ?? string.Empty,
            RelativePath = doc.RelativePath?.Trim() ?? string.Empty,
            ContentType = string.IsNullOrWhiteSpace(doc.ContentType) ? null : doc.ContentType.Trim(),
            Summary = string.IsNullOrWhiteSpace(doc.Summary) ? null : doc.Summary.Trim(),
            FetchedAt = doc.FetchedAt ?? DateTime.UtcNow
        }).Select(doc =>
        {
            if (string.IsNullOrWhiteSpace(doc.SourceUrl))
            {
                throw new ArgumentException("Each downloadedDoc must include sourceUrl.");
            }

            if (string.IsNullOrWhiteSpace(doc.RelativePath))
            {
                throw new ArgumentException("Each downloadedDoc must include relativePath.");
            }

            return doc;
        }).ToList();
    }

    /// <summary>
    /// The statuses a model may name. AwaitingReview is deliberately not among them: it is
    /// only ever the result of asking to complete.
    /// </summary>
    public static CoreGoalStatus ParseStatus(string status)
    {
        var wanted = status?.Trim() ?? string.Empty;
        if (StatusValues.Contains(wanted, StringComparer.OrdinalIgnoreCase) &&
            Enum.TryParse<CoreGoalStatus>(wanted, ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        throw new ArgumentException($"Invalid status '{status}'. Expected one of: {string.Join(", ", StatusValues)}");
    }
}

/// <summary>
/// Where the goal tools and the legacy store get their service. One seam, so tests can point
/// them at a temporary database and never touch the real config.db.
/// </summary>
public static class GoalToolServices
{
    private static Func<GoalTrackingService> _factory = () => new GoalTrackingService();

    public static GoalTrackingService Create()
    {
        return _factory();
    }

    /// <summary>Replaces the factory. Pass null to restore the default.</summary>
    public static void UseFactory(Func<GoalTrackingService>? factory)
    {
        _factory = factory ?? (() => new GoalTrackingService());
    }

    private static Func<IGoalCheckRunner> _checkRunner = () => new ShellGoalCheckRunner();

    /// <summary>What runs a criterion's check command.</summary>
    public static IGoalCheckRunner CreateCheckRunner()
    {
        return _checkRunner();
    }

    /// <summary>Replaces the check runner. Pass null to restore the real one.</summary>
    public static void UseCheckRunner(Func<IGoalCheckRunner>? factory)
    {
        _checkRunner = factory ?? (() => new ShellGoalCheckRunner());
    }
}

/// <summary>
/// Decides which project a goal tool call acts in (GOALSUPDATE.md §5.0.1).
/// </summary>
internal static class GoalProjectScope
{
    /// <summary>
    /// A project chat is confined to its project: a projectId argument naming another one is
    /// ignored and logged. A chat with no project must name one, and its first change in
    /// that project goes through the chat's permission path, once.
    /// </summary>
    public static async Task<GoalCaller> ResolveCallerAsync(string? requestedProjectId, ToolContext context, bool mutation, string? goalId = null)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        var contextProjectId = context.ProjectId?.Trim();
        var requested = requestedProjectId?.Trim();

        // A chat with no project need not repeat the project once the goal says it
        // (GOALSUPDATE.md §24.2): the goal it names, else the goal it is working on.
        if (string.IsNullOrWhiteSpace(contextProjectId) && string.IsNullOrWhiteSpace(requested))
        {
            var service = GoalToolServices.Create();
            if (!string.IsNullOrWhiteSpace(goalId))
            {
                requested = service.FindProjectOfGoal(goalId!);
                AutomatonDebug.Log($"GoalProjectScope.ResolveCallerAsync: projectless chat {context.SessionId} named no project - goal {goalId} gives {requested ?? "(no such goal)"}");
            }

            if (string.IsNullOrWhiteSpace(requested) && !string.IsNullOrWhiteSpace(context.SessionId))
            {
                requested = service.GetBoundProjectId(context.SessionId);
                AutomatonDebug.Log($"GoalProjectScope.ResolveCallerAsync: projectless chat {context.SessionId} named no project - its chosen goal gives {requested ?? "(none chosen)"}");
            }
        }

        if (!string.IsNullOrWhiteSpace(contextProjectId))
        {
            if (!string.IsNullOrWhiteSpace(requested) && !string.Equals(requested, contextProjectId, StringComparison.OrdinalIgnoreCase))
            {
                AutomatonDebug.LogWarning($"GoalProjectScope.ResolveCallerAsync: projectId argument '{requested}' ignored - this chat belongs to project '{contextProjectId}'");
            }

            // A Director worker claims and reports as its run, not as a chat, so that a task it
            // holds can be told apart from one a person's chat holds, and released with the run.
            if (string.Equals(context.Agent, GoalTrackingService.WorkerAgent, StringComparison.OrdinalIgnoreCase))
            {
                var run = GoalToolServices.Create().FindWorkerRun(context.SessionId);
                if (run != null)
                {
                    return GoalCaller.ForWorker(contextProjectId!, context.SessionId, run.DirectorGoalId, run.RunId).WithAvailableTools(context.AvailableToolIds);
                }
            }

            return GoalCaller.ForModel(contextProjectId!, context.SessionId).WithAvailableTools(context.AvailableToolIds);
        }

        if (string.IsNullOrWhiteSpace(requested))
        {
            throw new ArgumentException("projectId is required: this chat does not belong to a project and has not chosen a goal. Pass projectId, or choose a goal with goal_focus.");
        }

        if (!mutation)
        {
            AutomatonDebug.Log($"GoalProjectScope.ResolveCallerAsync: projectless chat {context.SessionId} reading goals of project {requested}");
            return GoalCaller.ForModel(requested!, context.SessionId).WithAvailableTools(context.AvailableToolIds);
        }

        var grants = GoalToolServices.Create();
        if (grants.HasProjectGrant(context.SessionId, requested!))
        {
            return GoalCaller.ForModel(requested!, context.SessionId).WithAvailableTools(context.AvailableToolIds);
        }

        AutomatonDebug.Log($"GoalProjectScope.ResolveCallerAsync: projectless chat {context.SessionId} wants to change goals in project {requested} - asking");
        if (context.AskPermissionCallback != null)
        {
            // Throws when the human says no, which is the refusal.
            await context.AskPermissionCallback(new PermissionRequest
            {
                Permission = "goals_cross_project",
                Patterns = new List<string> { requested! },
                Always = new List<string> { requested! },
                Metadata = new Dictionary<string, object>
                {
                    ["projectId"] = requested!,
                    ["reason"] = "This chat is not part of a project and wants to change that project's goals."
                }
            }).ConfigureAwait(false);
        }

        grants.RecordProjectGrant(context.SessionId, requested!);
        return GoalCaller.ForModel(requested!, context.SessionId).WithAvailableTools(context.AvailableToolIds);
    }
}

/// <summary>
/// Goal tool output: plain text, bounded in rows and characters. The old tools returned every
/// goal as indented JSON with its docs, and large tool results have caused loops before.
/// </summary>
internal static class GoalText
{
    private const int MaxResultChars = 6000;
    private const int MaxRows = 40;
    private const int MaxGoals = 20;

    public static string Clip(string? value, int max)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var single = value.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= max ? single : single.Substring(0, Math.Max(1, max - 1)).TrimEnd() + "…";
    }

    public static ToolResult Result(string title, string output, TrackedGoal goal)
    {
        return new ToolResult
        {
            Title = title,
            Output = Bound(output),
            Metadata = new Dictionary<string, object>
            {
                ["goalId"] = goal.Id,
                ["status"] = goal.Status.ToString(),
                ["filePath"] = GoalToolServices.Create().DatabasePath
            }
        };
    }

    public static ToolResult Refused(GoalRuleException refusal, List<string>? alreadyDone = null)
    {
        var text = new StringBuilder();
        if (alreadyDone != null && alreadyDone.Count > 0)
        {
            text.AppendLine("Done before the refusal: " + string.Join(" ", alreadyDone));
        }

        if (refusal is GoalGateRefusedException gate)
        {
            text.AppendLine("The goal cannot be completed yet. Outstanding:");
            foreach (var item in gate.Outstanding.Take(MaxRows))
            {
                text.AppendLine("- " + item);
            }
        }
        else
        {
            text.AppendLine("Refused: " + refusal.Message);
        }

        return new ToolResult { Title = "Refused", Output = Bound(text.ToString().TrimEnd()) };
    }

    public static string DescribeList(List<GoalHeader> headers)
    {
        if (headers.Count == 0)
        {
            return "No goals.";
        }

        var text = new StringBuilder();
        foreach (var header in headers.Take(MaxGoals))
        {
            text.AppendLine($"{header.Goal.Id}  [{header.Goal.Status}]  {header.Progress.Describe()}  \"{Clip(header.Goal.Title, 80)}\"");
        }

        if (headers.Count > MaxGoals)
        {
            text.AppendLine($"+{headers.Count - MaxGoals} more - filter with status to see them.");
        }

        text.Append("Pass goalId to see a goal's tasks and criteria.");
        return Bound(text.ToString());
    }

    public static string Describe(GoalTrackingService service, TrackedGoal goal)
    {
        var progress = GoalProgress.For(goal);
        var text = new StringBuilder();
        text.AppendLine($"goal: {goal.Id}  \"{Clip(goal.Title, 80)}\"");
        text.AppendLine($"status: {goal.Status}   progress: {progress.Describe()}");
        text.AppendLine($"working folder: {goal.WorkingFolder}");
        if (!string.Equals(Clip(goal.Description, 300), Clip(goal.Title, 300), StringComparison.Ordinal))
        {
            text.AppendLine($"description: {Clip(goal.Description, 300)}");
        }

        // Open work first, so a long finished history never hides what is left.
        var ordered = goal.Tasks.Where(task => !task.IsFinished).OrderBy(task => task.Ordinal)
            .Concat(goal.Tasks.Where(task => task.IsFinished).OrderBy(task => task.Ordinal))
            .ToList();

        text.AppendLine(ordered.Count == 0 ? "tasks: none (no plan yet)" : "tasks:");
        foreach (var task in ordered.Take(MaxRows))
        {
            var line = $"  {task.ShortId} {task.Status} - {Clip(task.Description, 300)}";
            if (task.DependsOn.Count > 0) line += $" | after {string.Join(",", task.DependsOn)}";
            if (!string.IsNullOrWhiteSpace(task.ClaimedBy)) line += $" | held by {task.ClaimedBy}";
            if (task.NeedsReview) line += " | NEEDS REVIEW";
            if (!string.IsNullOrWhiteSpace(task.BlockedReason)) line += $" | blocked: {Clip(task.BlockedReason, 200)}";
            if (!string.IsNullOrWhiteSpace(task.Note)) line += $" | note: {Clip(task.Note, 200)}";
            text.AppendLine(line);
        }

        if (ordered.Count > MaxRows)
        {
            text.AppendLine($"  +{ordered.Count - MaxRows} more task(s), all listed after these in order.");
        }

        text.AppendLine(goal.Criteria.Count == 0 ? "criteria: none" : "criteria:");
        foreach (var criterion in goal.Criteria.Take(MaxRows))
        {
            var proof = criterion.RequiredProof switch
            {
                GoalProofKind.Human => "human, at final review",
                GoalProofKind.Check => "needs check",
                _ => "any proof"
            };
            var state = criterion.IsSatisfied ? $"Met by {criterion.MetBy}" : criterion.Status.ToString();
            text.AppendLine($"  {criterion.ShortId} {state} ({proof}) - {Clip(criterion.Description, 300)}");
        }

        foreach (var pending in goal.PendingScopeChanges)
        {
            text.AppendLine($"awaiting human approval: {Clip(pending.Describe(), 300)}");
        }

        if (progress.NextRunnable != null)
        {
            text.AppendLine($"next runnable: {progress.NextRunnable.ShortId} - {Clip(progress.NextRunnable.Description, 120)}");
        }
        else if (!string.IsNullOrWhiteSpace(progress.WhyNothingRunnable))
        {
            text.AppendLine($"nothing runnable: {Clip(progress.WhyNothingRunnable, 300)}");
        }

        if (goal.Status == CoreGoalStatus.AwaitingReview)
        {
            text.AppendLine("This goal is with the human for review. There is nothing more to do on it.");
        }

        return Bound(text.ToString().TrimEnd());
    }

    internal static string Bound(string text, int max = MaxResultChars)
    {
        if (text.Length <= max)
        {
            return text;
        }

        return text.Substring(0, max - 80) + "\n[truncated - ask for one goal, one item or a later offset to see the rest]";
    }
}

/// <summary>
/// A goal flattened into lists of strings, as the Goals view and the CLI edit it. The
/// tracked form, with task status and proof, is <see cref="TrackedGoal"/>; <see cref="Tasks"/>
/// and <see cref="Criteria"/> carry it for the views that show it.
/// </summary>
public class ProjectGoal
{
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// The project ID this goal belongs to. Null for workspace-level goals.
    /// </summary>
    public string? ProjectId { get; set; }

    public string Description { get; set; } = string.Empty;
    public string WorkingFolder { get; set; } = string.Empty;
    [JsonPropertyName("downloaded_docs")]
    public List<GoalDownloadedDoc> DownloadedDocs { get; set; } = new();
    public List<string> SuccessCriteria { get; set; } = new();

    /// <summary>
    /// Always empty on load: milestones became tasks, which <see cref="Plan"/> lists. Anything
    /// put here before a save is added as new tasks.
    /// </summary>
    public List<GoalMilestone> Milestones { get; set; } = new();

    /// <summary>The task descriptions, in order.</summary>
    public List<string> Plan { get; set; } = new();

    public GoalStatus Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    // ── Read-only tracking detail, filled on load and ignored on save ──

    [JsonIgnore] public string Title { get; set; } = string.Empty;
    [JsonIgnore] public long Revision { get; set; }
    [JsonIgnore] public List<GoalTask> Tasks { get; set; } = new();
    [JsonIgnore] public List<GoalCriterion> Criteria { get; set; } = new();
    [JsonIgnore] public List<PendingScopeChange> PendingScopeChanges { get; set; } = new();
    [JsonIgnore] public string ProgressText { get; set; } = string.Empty;
    [JsonIgnore] public int TasksDone { get; set; }
    [JsonIgnore] public int TasksTotal { get; set; }
    [JsonIgnore] public string? ReviewSummary { get; set; }
    [JsonIgnore] public DateTime? ReviewRequestedAt { get; set; }
    [JsonIgnore] public bool CouldNotMigrate { get; set; }
    [JsonIgnore] public bool IsAwaitingReview => Status == GoalStatus.AwaitingReview;
    [JsonIgnore] public bool HasPendingScopeChanges => PendingScopeChanges.Count > 0;
    [JsonIgnore] public bool HasBlockedTask => Tasks.Any(task => task.Status == GoalTaskStatus.Blocked);

    internal static ProjectGoal From(GoalHeader header, bool couldNotMigrate)
    {
        var goal = header.Goal;
        var docs = new List<GoalDownloadedDoc>();
        try
        {
            docs = JsonSerializer.Deserialize<List<GoalDownloadedDoc>>(string.IsNullOrWhiteSpace(goal.DownloadedDocsJson) ? "[]" : goal.DownloadedDocsJson) ?? new();
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogError($"ProjectGoal.From: unreadable DownloadedDocs on goal {goal.Id} - {ex.Message}");
        }

        return new ProjectGoal
        {
            Id = goal.Id,
            ProjectId = goal.ProjectId,
            Description = goal.Description,
            WorkingFolder = goal.WorkingFolder,
            DownloadedDocs = docs,
            SuccessCriteria = goal.Criteria.OrderBy(criterion => criterion.Ordinal).Select(criterion => criterion.Description).ToList(),
            Plan = goal.Tasks.OrderBy(task => task.Ordinal).Select(task => task.Description).ToList(),
            Status = (GoalStatus)(int)goal.Status,
            CreatedAt = goal.CreatedAt,
            UpdatedAt = goal.UpdatedAt,
            Title = goal.Title,
            Revision = goal.Revision,
            Tasks = goal.Tasks,
            Criteria = goal.Criteria,
            PendingScopeChanges = goal.PendingScopeChanges,
            ProgressText = header.Progress.Describe(),
            TasksDone = header.Progress.Done,
            TasksTotal = header.Progress.Total,
            ReviewSummary = goal.ReviewSummary,
            ReviewRequestedAt = goal.ReviewRequestedAt,
            CouldNotMigrate = couldNotMigrate
        };
    }

    /// <summary>A copy of the fields a save compares, for the load snapshot.</summary>
    internal ProjectGoal Clone()
    {
        return new ProjectGoal
        {
            Id = Id,
            ProjectId = ProjectId,
            Description = Description,
            WorkingFolder = WorkingFolder,
            DownloadedDocs = JsonSerializer.Deserialize<List<GoalDownloadedDoc>>(JsonSerializer.Serialize(DownloadedDocs ?? new())) ?? new(),
            SuccessCriteria = new List<string>(SuccessCriteria ?? new()),
            Plan = new List<string>(Plan ?? new()),
            Status = Status,
            CreatedAt = CreatedAt,
            UpdatedAt = UpdatedAt,
            Revision = Revision
        };
    }
}

/// <summary>Mirrors <c>Automaton.Core.Models.GoalStatus</c>, value for value.</summary>
public enum GoalStatus
{
    Backlog,
    Active,
    Completed,
    Blocked,
    Cancelled,

    /// <summary>
    /// The model has finished and the goal waits for the human's one review. Appended so the
    /// stored integers keep their meaning.
    /// </summary>
    AwaitingReview
}
