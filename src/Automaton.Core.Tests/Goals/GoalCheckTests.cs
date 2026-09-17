using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Automaton.Tools.Tools;
using Microsoft.Data.Sqlite;
using Xunit;
using GoalStatus = Automaton.Core.Models.GoalStatus;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// A check command is the one kind of proof a model can produce for itself, so it has to be
/// proof: of the work as it is now, from a command that actually ran, with permission.
/// </summary>
[Collection("goal-tool-services")]
public sealed class GoalCheckTests : GoalTrackingTestBase
{
    private readonly FakeRunner _runner = new();

    public GoalCheckTests()
    {
        GoalToolServices.UseFactory(NewService);
        GoalToolServices.UseCheckRunner(() => _runner);
    }

    public override void Dispose()
    {
        GoalToolServices.UseCheckRunner(null);
        GoalToolServices.UseFactory(null);
        base.Dispose();
    }

    private Task<List<GoalCheckOutcome>> Run(string goalId, string? criterion = null, GoalCaller? caller = null, Func<string, string, Task>? approve = null, CancellationToken token = default)
    {
        return Service.RunChecksAsync(caller ?? Model, goalId, criterion, _runner, approve, token);
    }

    // ── Pass and fail ─────────────────────────────────────────────────────

    [Fact]
    public async Task APassingCheck_MeetsTheCriterion_ByCheck_AndAFailingOneDoesNot()
    {
        var goal = CreateGoal(Human, Criterion("Core builds", command: "dotnet build"), Criterion("Core tests pass", command: "dotnet test"));
        _runner.ExitCodes["dotnet build"] = 0;
        _runner.ExitCodes["dotnet test"] = 1;
        _runner.Output["dotnet test"] = "Failed Foo.Bar\nFailed!  - Failed: 1, Passed: 216";

        var outcomes = await Run(goal.Id);

        Assert.Equal(new[] { GoalCheckResult.Met, GoalCheckResult.NotMet }, outcomes.Select(outcome => outcome.Result));
        var criteria = Service.GetGoal(Human, goal.Id).Criteria;
        Assert.Equal(GoalProofSource.Check, criteria[0].MetBy);
        Assert.True(criteria[0].IsSatisfied);
        Assert.Equal(GoalCriterionStatus.NotMet, criteria[1].Status);
        Assert.Contains("exit code 1", criteria[1].Evidence);
        Assert.Contains("Failed: 1, Passed: 216", criteria[1].Evidence);
        Assert.Contains(GoalJournalKinds.Check, JournalKinds(goal.Id));
        Assert.Equal(2, Service.ListCheckRuns(Human, goal.Id).Count);
    }

    [Fact]
    public async Task WithChecksRunnable_AnUnmetCheckCriterion_IsOutstanding_NotSomethingForTheHuman()
    {
        var goal = CreateGoal(Human, Criterion("Core tests pass", command: "dotnet test"));
        FinishAllTasks(Model, goal.Id);

        var refused = Assert.Throws<GoalGateRefusedException>(() => Service.RequestCompletion(Model, goal.Id, "done"));
        Assert.Contains(refused.Outstanding, item => item.StartsWith("C1 needs its check to pass"));

        await Run(goal.Id);

        Assert.Equal(GoalCompletionOutcome.Completed, Service.RequestCompletion(Model, goal.Id, "done").Outcome);
    }

    [Fact]
    public void WhereChecksCannotRun_TheInterimRuleStillHolds_TheHumanConfirmsThem()
    {
        var service = NewService();
        service.ChecksExecutable = false;
        var goal = CreateGoal(Human, Criterion("Core tests pass", command: "dotnet test"));
        FinishAllTasks(Model, goal.Id);

        var result = service.RequestCompletion(Model, goal.Id, "done");

        Assert.Equal(GoalCompletionOutcome.AwaitingReview, result.Outcome);
        Assert.Equal(GoalProofSource.Human, service.AcceptReview(Human, goal.Id).Criteria[0].MetBy);
    }

    // ── Freshness by version ──────────────────────────────────────────────

    [Fact]
    public async Task ATaskChange_WhileTheCheckRuns_DiscardsTheResult_AndLeavesTheCriterionAlone()
    {
        var goal = CreateGoal(Human, Criterion("Core tests pass", command: "dotnet test"));
        _runner.DuringRun = () => Service.SetTaskStatus(OtherModel, goal.Id, "T3", GoalTaskStatus.Doing);

        var outcome = (await Run(goal.Id)).Single();

        Assert.Equal(GoalCheckResult.Discarded, outcome.Result);
        Assert.Contains("the plan changed while the check ran", outcome.Explanation);
        var criterion = Service.GetGoal(Human, goal.Id).Criteria[0];
        Assert.Equal(GoalCriterionStatus.Unverified, criterion.Status);
        Assert.Null(criterion.MetBy);
        Assert.Equal("Discarded", Service.ListCheckRuns(Human, goal.Id).Single().Result);
    }

    [Fact]
    public async Task ACommandOrFolderChange_WhileTheCheckRuns_AlsoDiscardsIt()
    {
        var goal = CreateGoal(Human, Criterion("Core tests pass", command: "dotnet test"));

        _runner.DuringRun = () => Service.UpdateCriterion(Human, goal.Id, "C1", null, GoalTrackingService.CheckCommandChange.To("echo ok"), null);
        Assert.Equal(GoalCheckResult.Discarded, (await Run(goal.Id)).Single().Result);

        _runner.DuringRun = () => Service.UpdateGoalFields(Human, goal.Id, new GoalFieldChanges { WorkingFolder = "D:\\moved" });
        Assert.Equal(GoalCheckResult.Discarded, (await Run(goal.Id)).Single().Result);

        _runner.DuringRun = null;
        Assert.Equal(GoalCheckResult.Met, (await Run(goal.Id)).Single().Result);
    }

    [Fact]
    public async Task WorkDoneAfterAPass_MakesItStale_AndTheGateAsksForAnotherRun()
    {
        var goal = CreateGoal(Human, Criterion("Core tests pass", command: "dotnet test"));
        await Run(goal.Id);
        FinishAllTasks(Model, goal.Id);

        var refused = Assert.Throws<GoalGateRefusedException>(() => Service.RequestCompletion(Model, goal.Id, "done"));
        Assert.Contains(refused.Outstanding, item => item.Contains("checked before the work last changed"));

        await Run(goal.Id);
        Assert.Equal(GoalCompletionOutcome.Completed, Service.RequestCompletion(Model, goal.Id, "done").Outcome);
    }

    [Fact]
    public async Task AFailingCheck_OnACompletedGoal_ReopensIt()
    {
        var goal = CreateGoal(Human, Criterion("Core tests pass", command: "dotnet test"));
        FinishAllTasks(Model, goal.Id);
        await Run(goal.Id);
        Service.RequestCompletion(Model, goal.Id, "done");

        _runner.ExitCodes["dotnet test"] = 1;
        await Run(goal.Id, caller: Human);

        var reopened = Service.GetGoal(Human, goal.Id);
        Assert.Equal(GoalStatus.Active, reopened.Status);
        Assert.Null(reopened.CompletedAt);
    }

    // ── Timeout, cancellation, partial failure ────────────────────────────

    [Fact]
    public async Task ATimeout_IsNotMet_AndTheNextCheckStillRuns()
    {
        var goal = CreateGoal(Human, Criterion("Slow suite", command: "slow"), Criterion("Fast suite", command: "fast"));
        _runner.TimesOut.Add("slow");

        var outcomes = await Run(goal.Id);

        Assert.Equal(new[] { GoalCheckResult.TimedOut, GoalCheckResult.Met }, outcomes.Select(outcome => outcome.Result));
        var slow = Service.GetGoal(Human, goal.Id).Criteria[0];
        Assert.Equal(GoalCriterionStatus.NotMet, slow.Status);
        Assert.Contains("timed out", slow.Evidence);
    }

    [Fact]
    public async Task ACancellation_LeavesTheRunningCriterionAsItWas_AndTheRestAreNotRun()
    {
        var goal = CreateGoal(Human, Criterion("First", command: "first"), Criterion("Second", command: "second"), Criterion("Third", command: "third"));
        using var cancel = new CancellationTokenSource();
        _runner.DuringRun = () =>
        {
            if (_runner.Commands.Count == 2)
            {
                cancel.Cancel();
            }
        };

        var outcomes = await Run(goal.Id, token: cancel.Token);

        Assert.Equal(new[] { GoalCheckResult.Met, GoalCheckResult.Cancelled, GoalCheckResult.NotRun }, outcomes.Select(outcome => outcome.Result));
        Assert.Equal(new[] { "first", "second" }, _runner.Commands);
        var criteria = Service.GetGoal(Human, goal.Id).Criteria;
        Assert.Equal(GoalCriterionStatus.Unverified, criteria[1].Status);
        Assert.Equal(GoalCriterionStatus.Unverified, criteria[2].Status);
    }

    [Fact]
    public async Task ACommandThatCannotStart_IsNotMet_WithTheReasonAsEvidence()
    {
        var goal = CreateGoal(Human, Criterion("Builds", command: "nonsense"));
        _runner.StartErrors["nonsense"] = "the working folder does not exist: C:\\work";

        var outcome = (await Run(goal.Id)).Single();

        Assert.Equal(GoalCheckResult.NotMet, outcome.Result);
        Assert.Contains("could not run", Service.GetGoal(Human, goal.Id).Criteria[0].Evidence);
    }

    [Fact]
    public void ARunLeftRunningByADeadProcess_IsClosed_ButARecentOneIsLeftAlone()
    {
        var goal = CreateGoal(Human, Criterion("Builds", command: "dotnet build"));
        var criterionId = goal.Criteria[0].Id;
        foreach (var (id, startedAt) in new[] { ("old-run", Now.AddHours(-3)), ("new-run", Now.AddMinutes(-1)) })
        {
            Database.Execute(@"
                INSERT INTO GoalCheckRuns (Id, GoalId, CriterionId, WorkRevision, Command, WorkingFolder, StartedAt, Result, StartedBy)
                VALUES (@Id, @GoalId, @CriterionId, 1, 'dotnet build', 'C:\work', @StartedAt, 'Running', 'chat:dead')",
                new SqliteParameter("@Id", id), new SqliteParameter("@GoalId", goal.Id), new SqliteParameter("@CriterionId", criterionId), new SqliteParameter("@StartedAt", startedAt.ToString("O")));
        }

        // At startup this runs once per database; here it is asked for directly.
        Assert.Equal(1, Service.CloseAbandonedCheckRuns());

        var runs = Database.Query("SELECT Id, Result FROM GoalCheckRuns ORDER BY Id").ToDictionary(row => (string)row["Id"]!, row => (string)row["Result"]!);
        Assert.Equal("Cancelled", runs["old-run"]);
        Assert.Equal("Running", runs["new-run"]);
    }

    // ── Rules ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task RunningACriterionWithNoCommand_OrAGoalWithNone_IsRefused()
    {
        var goal = CreateGoal(Human, Criterion("Looks right"));

        await Assert.ThrowsAsync<GoalRuleException>(() => Run(goal.Id, "C1"));
        await Assert.ThrowsAsync<GoalRuleException>(() => Run(goal.Id));
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task EveryCommandIsApproved_BeforeAnyRuns_AndARefusalRunsNothing()
    {
        var goal = CreateGoal(Human, Criterion("First", command: "first"), Criterion("Second", command: "second"));
        var asked = new List<string>();

        await Run(goal.Id, approve: (command, folder) =>
        {
            Assert.Empty(_runner.Commands);
            asked.Add($"{command}@{folder}");
            return Task.CompletedTask;
        });
        Assert.Equal(new[] { "first@C:\\work", "second@C:\\work" }, asked);

        _runner.Commands.Clear();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run(goal.Id, approve: (command, _) =>
            command == "second" ? throw new UnauthorizedAccessException("no") : Task.CompletedTask));
        Assert.Empty(_runner.Commands);
    }

    [Fact]
    public async Task AGoalInAnotherProject_CannotHaveItsChecksRun()
    {
        var goal = CreateGoal(Human, Criterion("Builds", command: "dotnet build"));

        await Assert.ThrowsAsync<GoalNotFoundException>(() => Run(goal.Id, caller: GoalCaller.ForModel(ProjectB, "chat-b")));
        Assert.Empty(_runner.Commands);
    }

    // ── The tool ──────────────────────────────────────────────────────────

    [Fact]
    public async Task GoalCheck_AsksAsTheShellToolDoes_AndReportsEachCheckWithItsTail()
    {
        var goal = CreateGoal(Human, Criterion("Core builds", command: "dotnet build"), Criterion("Core tests pass", command: "dotnet test"));
        _runner.ExitCodes["dotnet test"] = 1;
        _runner.Output["dotnet test"] = string.Join("\n", Enumerable.Range(1, 60).Select(line => $"test output line {line}"));
        var asked = new List<string>();
        var chat = new ToolContext
        {
            ProjectId = ProjectA,
            SessionId = "chat-1",
            AvailableToolIds = new[] { "goal_check", "goal_task" },
            AskPermissionCallback = request =>
            {
                asked.Add($"{request.Permission}:{request.Patterns.Single()}");
                return Task.CompletedTask;
            }
        };

        var result = await new GoalCheckTool().ExecuteAsync(JsonSerializer.Serialize(new { goalId = goal.Id }), chat);

        Assert.Equal("Checks: 1 of 2 passed", result.Title);
        Assert.Contains("C1 PASSED (exit 0)", result.Output);
        Assert.Contains("C2 FAILED (exit 1)", result.Output);
        Assert.Contains("| test output line 60", result.Output);
        Assert.DoesNotContain("| test output line 5\n", result.Output);
        Assert.True(result.Output.Length <= 6000);
        Assert.Equal(new[] { "shell:dotnet build", $"external_directory:{Path.Combine("C:\\work", "*")}", "shell:dotnet test", $"external_directory:{Path.Combine("C:\\work", "*")}" }, asked);
    }

    [Fact]
    public async Task GoalCheck_RefusedPermission_RunsNothing_AndChangesNothing()
    {
        var goal = CreateGoal(Human, Criterion("Core builds", command: "dotnet build"));
        var chat = new ToolContext
        {
            ProjectId = ProjectA,
            SessionId = "chat-1",
            AskPermissionCallback = _ => throw new UnauthorizedAccessException("denied")
        };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new GoalCheckTool().ExecuteAsync(JsonSerializer.Serialize(new { goalId = goal.Id }), chat));

        Assert.Empty(_runner.Commands);
        Assert.Empty(Service.ListCheckRuns(Human, goal.Id));
    }

    [Fact]
    public async Task TheRefusalToSayMet_NamesGoalCheck_OnlyToAChatThatHasIt()
    {
        var goal = CreateGoal(Human, Criterion("Core builds", command: "dotnet build"));
        var args = JsonSerializer.Serialize(new { goalId = goal.Id, criterion = "C1", status = "met", evidence = "it builds" });

        var with = await new GoalCriterionTool().ExecuteAsync(args, new ToolContext { ProjectId = ProjectA, SessionId = "a", AvailableToolIds = new[] { "goal_criterion", "goal_check" } });
        var without = await new GoalCriterionTool().ExecuteAsync(args, new ToolContext { ProjectId = ProjectA, SessionId = "b", AvailableToolIds = new[] { "goal_criterion" } });

        Assert.Contains("Run goal_check", with.Output);
        Assert.DoesNotContain("goal_check", without.Output);
    }

    // ── The real runner ───────────────────────────────────────────────────

    [Fact]
    public async Task TheShellRunner_ReportsExitCodes_KeepsOnlyTheTail_AndKillsOnTimeout()
    {
        var runner = new ShellGoalCheckRunner();
        var folder = Path.GetTempPath();
        var manyLines = OperatingSystem.IsWindows()
            ? "for /L %i in (1,1,200) do @echo line %i"
            : "for i in $(seq 1 200); do echo line $i; done";
        var sleep = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1 > nul" : "sleep 30";

        var passed = await runner.RunAsync("exit 0", folder, TimeSpan.FromSeconds(30), CancellationToken.None);
        var failed = await runner.RunAsync("exit 3", folder, TimeSpan.FromSeconds(30), CancellationToken.None);
        var noisy = await runner.RunAsync(manyLines, folder, TimeSpan.FromSeconds(30), CancellationToken.None);
        var slow = await runner.RunAsync(sleep, folder, TimeSpan.FromSeconds(1), CancellationToken.None);
        var nowhere = await runner.RunAsync("exit 0", Path.Combine(folder, Guid.NewGuid().ToString("N")), TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(0, passed.ExitCode);
        Assert.Equal(3, failed.ExitCode);
        Assert.Contains("line 200", noisy.OutputTail);
        Assert.DoesNotContain("line 100\n", noisy.OutputTail + "\n");
        Assert.True(noisy.OutputTail.Split('\n').Length <= ShellGoalCheckRunner.TailLines);
        Assert.True(slow.TimedOut);
        Assert.Null(slow.ExitCode);
        Assert.True(slow.Duration < TimeSpan.FromSeconds(15));
        Assert.NotNull(nowhere.StartError);
    }

    /// <summary>Stands in for running a process: scripted exit codes, and a hook for "meanwhile".</summary>
    private sealed class FakeRunner : IGoalCheckRunner
    {
        public Dictionary<string, int> ExitCodes { get; } = new();
        public Dictionary<string, string> Output { get; } = new();
        public Dictionary<string, string> StartErrors { get; } = new();
        public HashSet<string> TimesOut { get; } = new();
        public List<string> Commands { get; } = new();
        public Action? DuringRun { get; set; }

        public Task<GoalCheckExecution> RunAsync(string command, string workingFolder, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            DuringRun?.Invoke();

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(new GoalCheckExecution { Cancelled = true });
            }

            if (StartErrors.TryGetValue(command, out var startError))
            {
                return Task.FromResult(new GoalCheckExecution { StartError = startError });
            }

            if (TimesOut.Contains(command))
            {
                return Task.FromResult(new GoalCheckExecution { TimedOut = true, Duration = timeout });
            }

            return Task.FromResult(new GoalCheckExecution
            {
                ExitCode = ExitCodes.TryGetValue(command, out var code) ? code : 0,
                OutputTail = Output.TryGetValue(command, out var output) ? output : "ok",
                Duration = TimeSpan.FromSeconds(2)
            });
        }
    }
}
