using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

public class SetGoalsTool : BaseTool<SetGoalsToolParameters>
{
    private static readonly JsonSchema MilestoneSchema = GoalSchemas.CreateMilestoneSchema();
    private static readonly JsonSchema DownloadedDocSchema = GoalSchemas.CreateDownloadedDocSchema();

    public override string Id => "set_goals";

    public override string Description => "Create a new project goal. Every goal must include the exact projectId for the current project and a working folder.";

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
                Description = "List of success criteria for the goal",
                Items = new JsonSchema { Type = "string" }
            },
            ["milestones"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Optional milestones for tracking progress",
                Items = MilestoneSchema
            },
            ["plan"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Optional plan steps for achieving the goal",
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
        
        AutomatonDebug.Log($"SetGoalsTool.ExecuteInternalAsync: Entry - description={parameters?.Description?.Substring(0, Math.Min(50, parameters?.Description?.Length ?? 0))}...");
        var projectId = GoalProjectScope.ResolveProjectId(parameters?.ProjectId ?? string.Empty, context);

        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new ArgumentException("projectId is required");
        }

        if (string.IsNullOrWhiteSpace(parameters.Description))
        {
            throw new ArgumentException("description is required");
        }

        var store = new GoalStore(projectId);
        var goals = await store.LoadGoalsAsync();
        var now = DateTime.UtcNow;

        var goal = new ProjectGoal
        {
            Id = Guid.NewGuid().ToString(),
            ProjectId = projectId,
            Description = parameters.Description.Trim(),
            WorkingFolder = GoalSchemas.RequireWorkingFolder(parameters.WorkingFolder),
            DownloadedDocs = GoalSchemas.NormalizeDownloadedDocs(parameters.DownloadedDocs),
            SuccessCriteria = parameters.SuccessCriteria ?? new List<string>(),
            Milestones = GoalSchemas.NormalizeMilestones(parameters.Milestones),
            Plan = parameters.Plan ?? new List<string>(),
            CreatedAt = now,
            UpdatedAt = now,
            Status = GoalStatus.Active
        };

        goals.Add(goal);
        await store.SaveGoalsAsync(goals);

        AutomatonDebug.Log($"SetGoalsTool.ExecuteInternalAsync: Exiting - goalId={goal.Id}");
        return new ToolResult
        {
            Title = "Goal created",
            Output = GoalOutput.FormatSingleGoal("Created goal.", goal),
            Metadata = new Dictionary<string, object>
            {
                ["goalId"] = goal.Id,
                ["status"] = goal.Status.ToString(),
                ["filePath"] = ConfigDatabase.Instance.DatabasePath
            }
        };
    }
}

public class GetGoalsTool : BaseTool<GetGoalsToolParameters>
{
    public override string Id => "get_goals";

    public override string Description => "Read the goal list for a project, optionally filtering by goal ID or status. In a project chat, use the exact current projectId from context.";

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
        var projectId = GoalProjectScope.ResolveProjectId(parameters.ProjectId, context);

        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new ArgumentException("projectId is required");
        }

        var store = new GoalStore(projectId);
        var goals = await store.LoadGoalsAsync();
        var filteredGoals = GoalQueries.ApplyFilters(goals, parameters.GoalId, parameters.Status, projectId).ToList();
        var goalsMissingWorkingFolder = filteredGoals
            .Where(goal => string.IsNullOrWhiteSpace(goal.WorkingFolder))
            .Select(goal => goal.Id)
            .ToList();
        var goalsMissingDocumentation = filteredGoals
            .Where(goal => goal.DownloadedDocs == null || goal.DownloadedDocs.Count == 0)
            .Select(goal => goal.Id)
            .ToList();
        var output = GoalOutput.FormatGoalList(filteredGoals);
        var warnings = new List<string>();

        if (goalsMissingWorkingFolder.Count > 0)
        {
            warnings.Add("Warning: One or more goals are missing workingFolder. Ask the user for the working folder before updating or acting on those goals.");
        }

        if (goalsMissingDocumentation.Count > 0)
        {
            //warnings.Add("Documentation pass required: one or more goals are missing downloaded_docs. Use webfetch to gather authoritative docs and code samples, store them under each goal's workingFolder/.automaton/docs/<goalId>/, update the goal's downloaded_docs, and review those docs before making code changes.");
        }

        if (warnings.Count > 0)
        {
            output = string.Join("\n", warnings) + "\n" + output;
        }

        return new ToolResult
        {
            Title = filteredGoals.Count == 0 ? "No goals found" : $"Found {filteredGoals.Count} goal(s)",
            Output = output,
            Metadata = new Dictionary<string, object>
            {
                ["count"] = filteredGoals.Count,
                ["goalsMissingWorkingFolder"] = goalsMissingWorkingFolder,
                ["goalsMissingDocumentation"] = goalsMissingDocumentation,
                ["filePath"] = ConfigDatabase.Instance.DatabasePath
            }
        };
    }
}

public class UpdateGoalsTool : BaseTool<UpdateGoalsToolParameters>
{
    private static readonly JsonSchema MilestoneSchema = GoalSchemas.CreateMilestoneSchema();
    private static readonly JsonSchema DownloadedDocSchema = GoalSchemas.CreateDownloadedDocSchema();

    public override string Id => "update_goals";

    public override string Description => "Update an existing goal by ID. Every goal must keep a working folder.";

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
                Description = "Optional replacement list of success criteria",
                Items = new JsonSchema { Type = "string" }
            },
            ["milestones"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Optional replacement list of milestones",
                Items = MilestoneSchema
            },
            ["plan"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Optional replacement list of plan steps",
                Items = new JsonSchema { Type = "string" }
            },
            ["status"] = Property("string", "Optional new status", GoalSchemas.StatusValues)
        },
        new List<string> { "projectId", "goalId" });

    protected override async Task<ToolResult> ExecuteInternalAsync(UpdateGoalsToolParameters parameters, ToolContext context)
    {
        var projectId = GoalProjectScope.ResolveProjectId(parameters.ProjectId, context);

        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new ArgumentException("projectId is required");
        }

        if (string.IsNullOrWhiteSpace(parameters.GoalId))
        {
            throw new ArgumentException("goalId is required");
        }

        var store = new GoalStore(projectId);
        var goals = await store.LoadGoalsAsync();
        var goal = goals.FirstOrDefault(x => string.Equals(x.Id, parameters.GoalId, StringComparison.OrdinalIgnoreCase));

        if (goal == null)
        {
            throw new InvalidOperationException($"Goal not found: {parameters.GoalId}");
        }

        if (parameters.Description != null)
        {
            goal.Description = parameters.Description.Trim();
        }

        if (parameters.WorkingFolder != null)
        {
            goal.WorkingFolder = GoalSchemas.RequireWorkingFolder(parameters.WorkingFolder);
        }

        if (parameters.DownloadedDocs != null)
        {
            goal.DownloadedDocs = GoalSchemas.NormalizeDownloadedDocs(parameters.DownloadedDocs);
        }

        if (parameters.SuccessCriteria != null)
        {
            goal.SuccessCriteria = parameters.SuccessCriteria;
        }

        if (parameters.Milestones != null)
        {
            goal.Milestones = GoalSchemas.NormalizeMilestones(parameters.Milestones);
        }

        if (parameters.Plan != null)
        {
            goal.Plan = parameters.Plan;
        }

        if (parameters.Status != null)
        {
            goal.Status = GoalSchemas.ParseStatus(parameters.Status);
        }

        if (string.IsNullOrWhiteSpace(goal.WorkingFolder))
        {
            throw new InvalidOperationException("Goal is missing workingFolder. Ask the user for the working folder before updating this goal.");
        }

        goal.UpdatedAt = DateTime.UtcNow;
        await store.SaveGoalsAsync(goals);

        return new ToolResult
        {
            Title = "Goal updated",
            Output = GoalOutput.FormatSingleGoal("Updated goal.", goal),
            Metadata = new Dictionary<string, object>
            {
                ["goalId"] = goal.Id,
                ["status"] = goal.Status.ToString(),
                ["filePath"] = ConfigDatabase.Instance.DatabasePath
            }
        };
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
        var projectId = GoalProjectScope.ResolveProjectId(parameters.ProjectId, context);

        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new ArgumentException("projectId is required");
        }

        if (string.IsNullOrWhiteSpace(parameters.GoalId))
        {
            throw new ArgumentException("goalId is required");
        }

        var store = new GoalStore(projectId);
        var goals = await store.LoadGoalsAsync();
        var goal = goals.FirstOrDefault(x => string.Equals(x.Id, parameters.GoalId, StringComparison.OrdinalIgnoreCase));

        if (goal == null)
        {
            throw new InvalidOperationException($"Goal not found: {parameters.GoalId}");
        }

        goals.Remove(goal);
        await store.SaveGoalsAsync(goals);

        return new ToolResult
        {
            Title = "Goal deleted",
            Output = GoalOutput.FormatSingleGoal("Deleted goal.", goal),
            Metadata = new Dictionary<string, object>
            {
                ["goalId"] = goal.Id,
                ["status"] = goal.Status.ToString(),
                ["remainingCount"] = goals.Count,
                ["filePath"] = ConfigDatabase.Instance.DatabasePath
            }
        };
    }
}

public sealed class GoalStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Creates a GoalStore for project-specific goals.
    /// Goals are stored in the centralized SQLite database.
    /// </summary>
    /// <param name="projectId">The project ID.</param>
    public GoalStore(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new ArgumentException("projectId is required", nameof(projectId));
        }
        
        ProjectId = projectId;
    }

    public string ProjectId { get; }

    /// <summary>
    /// Creates a GoalStore for project-specific goals.
    /// </summary>
    public static GoalStore ForProject(string workingDirectory, string projectId)
    {
        return new GoalStore(projectId);
    }

    public Task<List<ProjectGoal>> LoadGoalsAsync()
    {
        return Task.Run(() =>
        {
            var goals = new List<ProjectGoal>();
            var db = ConfigDatabase.Instance;
            
            var rows = db.Query(
                "SELECT * FROM Goals WHERE ProjectId = @ProjectId ORDER BY UpdatedAt DESC",
                new Microsoft.Data.Sqlite.SqliteParameter("@ProjectId", ProjectId));

            foreach (var row in rows)
            {
                var goal = new ProjectGoal
                {
                    Id = row["Id"] as string ?? "",
                    ProjectId = row["ProjectId"] as string ?? ProjectId,
                    Description = row["Description"] as string ?? "",
                    WorkingFolder = row["WorkingFolder"] as string ?? "",
                    Status = (GoalStatus)(row["Status"] as long? ?? 0),
                    CreatedAt = DateTime.Parse(row["CreatedAt"] as string ?? DateTime.UtcNow.ToString("O")),
                    UpdatedAt = DateTime.Parse(row["UpdatedAt"] as string ?? DateTime.UtcNow.ToString("O"))
                };

                // Deserialize JSON columns
                if (row["DownloadedDocs"] is string docsJson && !string.IsNullOrEmpty(docsJson))
                    goal.DownloadedDocs = JsonSerializer.Deserialize<List<GoalDownloadedDoc>>(docsJson) ?? new();
                if (row["SuccessCriteria"] is string criteriaJson && !string.IsNullOrEmpty(criteriaJson))
                    goal.SuccessCriteria = JsonSerializer.Deserialize<List<string>>(criteriaJson) ?? new();
                if (row["Milestones"] is string milestonesJson && !string.IsNullOrEmpty(milestonesJson))
                    goal.Milestones = JsonSerializer.Deserialize<List<GoalMilestone>>(milestonesJson) ?? new();
                if (row["Plan"] is string planJson && !string.IsNullOrEmpty(planJson))
                    goal.Plan = JsonSerializer.Deserialize<List<string>>(planJson) ?? new();

                goals.Add(goal);
            }

            return goals;
        });
    }

    public Task SaveGoalsAsync(List<ProjectGoal> goals)
    {
        return Task.Run(() =>
        {
            var db = ConfigDatabase.Instance;
            var now = DateTime.UtcNow.ToString("O");

            // Get existing goal IDs for this project
            var existingIds = db.Query(
                "SELECT Id FROM Goals WHERE ProjectId = @ProjectId",
                new Microsoft.Data.Sqlite.SqliteParameter("@ProjectId", ProjectId))
                .Select(r => r["Id"] as string ?? "").ToHashSet();

            var newIds = goals.Select(g => g.Id).ToHashSet();

            // Delete goals that are no longer present
            foreach (var oldId in existingIds.Except(newIds))
            {
                db.Execute("DELETE FROM Goals WHERE Id = @Id", 
                    new Microsoft.Data.Sqlite.SqliteParameter("@Id", oldId));
            }

            // Insert or update goals
            foreach (var goal in goals)
            {
                db.Execute(@"
                    INSERT OR REPLACE INTO Goals 
                    (Id, ProjectId, Description, WorkingFolder, DownloadedDocs, SuccessCriteria, Milestones, Plan, Status, CreatedAt, UpdatedAt)
                    VALUES (@Id, @ProjectId, @Description, @WorkingFolder, @DownloadedDocs, @SuccessCriteria, @Milestones, @Plan, @Status, @CreatedAt, @UpdatedAt)",
                    new Microsoft.Data.Sqlite.SqliteParameter("@Id", goal.Id),
                    new Microsoft.Data.Sqlite.SqliteParameter("@ProjectId", goal.ProjectId ?? ProjectId),
                    new Microsoft.Data.Sqlite.SqliteParameter("@Description", goal.Description),
                    new Microsoft.Data.Sqlite.SqliteParameter("@WorkingFolder", goal.WorkingFolder ?? (object)DBNull.Value),
                    new Microsoft.Data.Sqlite.SqliteParameter("@DownloadedDocs", JsonSerializer.Serialize(goal.DownloadedDocs)),
                    new Microsoft.Data.Sqlite.SqliteParameter("@SuccessCriteria", JsonSerializer.Serialize(goal.SuccessCriteria)),
                    new Microsoft.Data.Sqlite.SqliteParameter("@Milestones", JsonSerializer.Serialize(goal.Milestones)),
                    new Microsoft.Data.Sqlite.SqliteParameter("@Plan", JsonSerializer.Serialize(goal.Plan)),
                    new Microsoft.Data.Sqlite.SqliteParameter("@Status", (int)goal.Status),
                    new Microsoft.Data.Sqlite.SqliteParameter("@CreatedAt", goal.CreatedAt.ToString("O")),
                    new Microsoft.Data.Sqlite.SqliteParameter("@UpdatedAt", now));
            }
        });
    }
}

internal static class GoalSchemas
{
    public static readonly List<string> StatusValues = new() { "active", "completed", "blocked", "cancelled" };

    public static string RequireWorkingFolder(string? workingFolder)
    {
        var normalized = workingFolder?.Trim();
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            return normalized;
        }

        throw new ArgumentException("workingFolder is required. Ask the user for the working folder instead of guessing.");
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
                }
            },
            Required = new List<string> { "description" },
            AdditionalProperties = false
        };
    }

    public static List<GoalMilestone> NormalizeMilestones(List<GoalMilestone>? milestones)
    {
        if (milestones == null)
        {
            return new List<GoalMilestone>();
        }

        return milestones.Select(milestone => new GoalMilestone
        {
            Id = string.IsNullOrWhiteSpace(milestone.Id) ? Guid.NewGuid().ToString() : milestone.Id,
            Description = milestone.Description,
            Criteria = milestone.Criteria ?? new List<string>(),
            DependsOn = milestone.DependsOn ?? new List<string>()
        }).ToList();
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

    public static GoalStatus ParseStatus(string status)
    {
        if (Enum.TryParse<GoalStatus>(status, ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        throw new ArgumentException($"Invalid status '{status}'. Expected one of: {string.Join(", ", StatusValues)}");
    }
}

internal static class GoalProjectScope
{
    public static string ResolveProjectId(string? requestedProjectId, ToolContext context)
    {
        var contextProjectId = context.ProjectId?.Trim();
        var requested = requestedProjectId?.Trim();

        if (!string.IsNullOrWhiteSpace(contextProjectId))
        {
            return contextProjectId;
        }

        return requested ?? string.Empty;
    }
}

internal static class GoalQueries
{
    public static IEnumerable<ProjectGoal> ApplyFilters(IEnumerable<ProjectGoal> goals, string? goalId, string? status, string? projectId = null)
    {
        var filtered = goals;

        if (!string.IsNullOrWhiteSpace(goalId))
        {
            filtered = filtered.Where(goal => string.Equals(goal.Id, goalId, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var parsedStatus = GoalSchemas.ParseStatus(status);
            filtered = filtered.Where(goal => goal.Status == parsedStatus);
        }

        // Filter by project ID (null means workspace-level goals only)
        if (projectId != null)
        {
            filtered = filtered.Where(goal => string.Equals(goal.ProjectId, projectId, StringComparison.OrdinalIgnoreCase));
        }

        return filtered.OrderByDescending(goal => goal.UpdatedAt).ThenByDescending(goal => goal.CreatedAt);
    }
}

internal static class GoalOutput
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string FormatGoalList(List<ProjectGoal> goals)
    {
        if (goals.Count == 0)
        {
            return "[]";
        }

        return JsonSerializer.Serialize(goals, JsonOptions);
    }

    public static string FormatSingleGoal(string prefix, ProjectGoal goal)
    {
        var builder = new StringBuilder();
        builder.AppendLine(prefix);
        builder.Append(JsonSerializer.Serialize(goal, JsonOptions));
        return builder.ToString();
    }
}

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
    public List<GoalMilestone> Milestones { get; set; } = new();
    public List<string> Plan { get; set; } = new();
    public GoalStatus Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public enum GoalStatus
{
    Backlog,
    Active,
    Completed,
    Blocked,
    Cancelled
}
