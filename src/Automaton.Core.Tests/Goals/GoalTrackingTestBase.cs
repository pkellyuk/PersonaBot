using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services;
using Automaton.Core.Services.Goals;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// A temp config.db, a movable clock, and the callers the goal tests keep needing.
/// </summary>
public abstract class GoalTrackingTestBase : IDisposable
{
    protected const string ProjectA = "project-a";
    protected const string ProjectB = "project-b";

    private readonly string _directory;

    protected GoalTrackingTestBase()
    {
        _directory = Path.Combine(Path.GetTempPath(), "automaton-goal-tests", Guid.NewGuid().ToString("N"));
        Database = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        Now = new DateTime(2026, 9, 17, 9, 0, 0, DateTimeKind.Utc);
        Service = NewService();
    }

    protected ConfigDatabase Database { get; }
    protected GoalTrackingService Service { get; }
    protected DateTime Now { get; set; }

    protected GoalCaller Human => GoalCaller.ForHuman(ProjectA);
    protected GoalCaller Model => GoalCaller.ForModel(ProjectA, "chat-1");
    protected GoalCaller OtherModel => GoalCaller.ForModel(ProjectA, "chat-2");

    protected GoalTrackingService NewService()
    {
        return new GoalTrackingService(Database, () => Now);
    }

    /// <summary>A goal with three tasks (T2 depends on T1) and the given criteria.</summary>
    protected TrackedGoal CreateGoal(GoalCaller? caller = null, params GoalCriterionDraft[] criteria)
    {
        return Service.CreateGoal(caller ?? Human, new GoalDraft
        {
            Description = "Ship the transcript store",
            WorkingFolder = "C:\\work",
            Tasks =
            {
                new GoalTaskDraft { Description = "Design the tables" },
                new GoalTaskDraft { Description = "Write the store", DependsOn = { "T1" } },
                new GoalTaskDraft { Description = "Write the docs" }
            },
            Criteria = criteria.ToList()
        });
    }

    protected static GoalCriterionDraft Criterion(string description, GoalProofKind? proof = null, string? command = null)
    {
        return new GoalCriterionDraft { Description = description, RequiredProof = proof, CheckCommand = command };
    }

    protected void FinishAllTasks(GoalCaller caller, string goalId)
    {
        foreach (var task in Service.GetGoal(caller, goalId).Tasks.OrderBy(task => task.Ordinal))
        {
            if (task.IsFinished)
            {
                continue;
            }

            Service.SetTaskStatus(caller, goalId, task.ShortId, GoalTaskStatus.Doing);
            Service.SetTaskStatus(caller, goalId, task.ShortId, GoalTaskStatus.Done, evidence: $"did {task.ShortId}");
        }
    }

    /// <summary>A row as the code before the goals update wrote it: version 0, JSON lists.</summary>
    protected string InsertLegacyGoal(
        string projectId,
        string plan = "[]",
        string milestones = "[]",
        string criteria = "[]",
        GoalStatus status = GoalStatus.Active,
        string? id = null)
    {
        var goalId = id ?? Guid.NewGuid().ToString();
        var stamp = Now.ToString("O");
        Database.Execute(@"
            INSERT INTO Goals (Id, ProjectId, Description, WorkingFolder, DownloadedDocs, SuccessCriteria, Milestones, Plan, Status, CreatedAt, UpdatedAt)
            VALUES (@Id, @ProjectId, @Description, 'C:\work', '[]', @Criteria, @Milestones, @Plan, @Status, @Now, @Now)",
            new SqliteParameter("@Id", goalId),
            new SqliteParameter("@ProjectId", projectId),
            new SqliteParameter("@Description", "A goal from before the update"),
            new SqliteParameter("@Criteria", criteria),
            new SqliteParameter("@Milestones", milestones),
            new SqliteParameter("@Plan", plan),
            new SqliteParameter("@Status", (int)status),
            new SqliteParameter("@Now", stamp));
        return goalId;
    }

    protected List<string> JournalKinds(string goalId)
    {
        return Service.ReadJournal(Human, goalId, 200).Select(entry => entry.Kind).ToList();
    }

    public virtual void Dispose()
    {
        Database.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
