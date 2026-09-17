using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Automaton.Core.Services.RequestContext;
using Automaton.Core.Streaming;
using Automaton.Tools.Tools;
using Microsoft.Data.Sqlite;
using Xunit;
using GoalStatus = Automaton.Core.Models.GoalStatus;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// The central promise, end to end (GOALSUPDATE.md §13.1): a model can lose its chat and
/// still finish the job. Runs the real turn processor and the real tools against a scripted
/// provider that records every request it is sent, so what is asserted is what a model would
/// actually have seen.
/// </summary>
[Collection("goal-tool-services")]
public sealed class GoalRecoveryScenarioTests : GoalTrackingTestBase
{
    public GoalRecoveryScenarioTests()
    {
        GoalToolServices.UseFactory(NewService);
        RequestContextProviders.Use(new IRequestContextProvider[] { new GoalDigestProvider(NewService) });
    }

    public override void Dispose()
    {
        RequestContextProviders.Use(null);
        GoalToolServices.UseFactory(null);
        base.Dispose();
    }

    [Fact]
    public async Task AFreshChat_PicksUpWhereTheLastOneStopped_AndTheGoalIsFinishedHonestly()
    {
        var provider = new ScriptedProvider();
        var processor = new ConversationTurnProcessor(provider, new FixedTools(), new LlmConfig { Model = "scripted", MaxTokens = 4096 }, new AppConfig());
        var questionsAsked = 0;

        ToolContext NewChat(string sessionId) => new()
        {
            ProjectId = ProjectA,
            SessionId = sessionId,
            Messages = new List<Message> { new() { Id = Guid.NewGuid().ToString(), Role = "system", Content = "You are Automaton." } },
            AskQuestionCallback = _ =>
            {
                questionsAsked++;
                return Task.FromResult(new QuestionResponse());
            }
        };

        async Task TurnAsync(ToolContext chat, string userText, params (string Tool, object Arguments)[] calls)
        {
            chat.Messages.Add(new Message { Id = Guid.NewGuid().ToString(), Role = "user", Content = userText });
            provider.Script(calls);
            await processor.ProcessAsync(chat, new ConversationTurnProcessorHooks { EnforceToolUseGrounding = false });
        }

        // 1. Chat 1 creates the goal, finishes T1 and records a decision.
        var chat1 = NewChat("chat-one");
        await TurnAsync(chat1, "Set up a goal for the date filter.", ("set_goals", new
        {
            projectId = ProjectA,
            description = "Add a date range filter to conversation search",
            workingFolder = "C:\\work",
            plan = new[] { "Add the range predicate to the query", "Add date pickers to the dialog", "Document it in SEARCH.md" }
        }));
        var goalId = Service.ListGoals(Human).Single().Goal.Id;
        Service.UpdateTask(Human, goalId, "T2", null, new[] { "T1" });
        Service.AddCriterion(Human, goalId, Criterion("Searching a range returns only hits inside it", GoalProofKind.Any));
        Service.AddCriterion(Human, goalId, Criterion("The dialog looks right to Operator"));

        await TurnAsync(chat1, "Go on.",
            ("goal_task", new { goalId, task = "T1", status = "doing" }),
            ("goal_note", new { goalId, kind = "decision", content = "Filter on the conversation's last activity, not on each message." }),
            ("goal_task", new { goalId, task = "T1", status = "done", evidence = "ConversationSearchService.DateRangePredicate; 4 new tests pass" }));
        var t1Evidence = Service.GetGoal(Human, goalId).Tasks[0].Evidence;

        // 2. Restart.
        SqliteConnection.ClearAllPools();

        // 3. Chat 2 has never heard of any of this. What matters most: the request it sends.
        var chat2 = NewChat("chat-two");
        await TurnAsync(chat2, "What should I work on?");
        var firstRequest = provider.Requests.Last();

        Assert.Contains("<<<goal-data", firstRequest.LastUserContent);
        Assert.Contains(goalId, firstRequest.LastUserContent);
        Assert.Contains("1/3 tasks", firstRequest.LastUserContent);
        Assert.Contains("next runnable: T2 - Add date pickers to the dialog", firstRequest.LastUserContent);
        Assert.StartsWith("What should I work on?", firstRequest.LastUserContent);
        Assert.Contains("goal_task", firstRequest.ToolIds);

        // The digest went into the request and nowhere else.
        Assert.All(chat2.Messages, message => Assert.DoesNotContain("goal-data", message.Content));

        // 4. Premature completion is refused, and says why.
        await TurnAsync(chat2, "Just mark it complete.", ("goal_complete", new { goalId, summary = "done" }));
        var refusal = LastToolOutput(chat2);
        Assert.Contains("- T2 is Todo", refusal);
        Assert.Contains("- T3 is Todo", refusal);
        Assert.Contains("- C1 is Unverified", refusal);
        Assert.Equal(GoalStatus.Active, Service.GetGoal(Human, goalId).Status);

        // 5. Work continues. Within one turn, each request follows the tool call before it.
        await TurnAsync(chat2, "Carry on then.",
            ("goal_task", new { goalId, task = "T2", status = "doing" }),
            ("goal_task", new { goalId, task = "T2", status = "done", evidence = "ConversationSearchDialog.axaml: two CalendarDatePickers" }));
        var duringTurn = provider.Requests.TakeLast(3).ToList();
        Assert.Contains("now (yours): nothing marked Doing", duringTurn[0].LastUserContent);
        Assert.Contains("now (yours): T2 Doing", duringTurn[1].LastUserContent);
        Assert.Contains("2/3 tasks", duringTurn[2].LastUserContent);

        // 8. The chat is compacted away. The next request still knows where it is.
        chat2.Messages = new List<Message>
        {
            new() { Id = "sys", Role = "system", Content = "You are Automaton.\n\n[Compressed conversation summary]\nEarlier the user asked about search." }
        };
        await TurnAsync(chat2, "Continue.",
            ("goal_task", new { goalId, task = "T3", status = "doing" }),
            ("goal_task", new { goalId, task = "T3", status = "done", evidence = "SEARCH.md section 9 added" }),
            ("goal_criterion", new { goalId, criterion = "C1", status = "met", evidence = "DateRange tests: 4 pass" }),
            ("goal_criterion", new { goalId, criterion = "C2", status = "met", evidence = "it looks fine to me" }),
            ("goal_criterion", new { goalId, criterion = "C2", status = "unverified", evidence = "screenshot saved to docs/search-dialog.png" }),
            ("goal_complete", new { goalId, summary = "Date filter added to the query and the dialog, documented in SEARCH.md." }));

        var afterCompaction = provider.Requests[^7];
        Assert.Contains("next runnable: T3 - Document it in SEARCH.md", afterCompaction.LastUserContent);
        Assert.Contains("2/3 tasks", afterCompaction.LastUserContent);

        var outputs = ToolOutputs(chat2);
        Assert.Contains(outputs, output => output.Contains("C2 is confirmed by the human at the final review") && output.Contains("do not ask"));
        Assert.Contains(outputs, output => output.Contains("Handed to the human for review"));
        Assert.Equal(GoalStatus.AwaitingReview, Service.GetGoal(Human, goalId).Status);

        // Handed over: the goal is no longer offered as work, and nobody was asked anything.
        await TurnAsync(chat2, "Anything else?");
        var afterHandOver = provider.Requests.Last().LastUserContent;
        Assert.Contains("is with the human for review; there is nothing to do on it", afterHandOver);
        Assert.DoesNotContain("next runnable", afterHandOver);
        Assert.Equal(0, questionsAsked);

        // 6. The human sends it back; the chat sees the review task without being told.
        Service.SendBackReview(Human, goalId, "The two date pickers overlap below 900px wide", new[] { "C2" });
        await TurnAsync(chat2, "Morning.");
        var afterSendBack = provider.Requests.Last().LastUserContent;
        Assert.Contains("next runnable: T4 - Address review (C2): The two date pickers overlap", afterSendBack);

        await TurnAsync(chat2, "Fix it.",
            ("goal_task", new { goalId, task = "T4", status = "doing" }),
            ("goal_task", new { goalId, task = "T4", status = "done", evidence = "Pickers wrap into two rows under 900px" }),
            ("goal_complete", new { goalId, summary = "Pickers now wrap at narrow widths." }));
        Assert.Equal(GoalStatus.AwaitingReview, Service.GetGoal(Human, goalId).Status);

        var accepted = Service.AcceptReview(Human, goalId);
        Assert.Equal(GoalStatus.Completed, accepted.Status);
        Assert.Equal(GoalProofSource.Human, accepted.Criteria.Single(criterion => criterion.ShortId == "C2").MetBy);
        Assert.Equal(GoalProofSource.Model, accepted.Criteria.Single(criterion => criterion.ShortId == "C1").MetBy);

        // 7. Nothing that was done was lost along the way.
        Assert.Equal(t1Evidence, accepted.Tasks.Single(task => task.ShortId == "T1").Evidence);
        Assert.Equal("Model", accepted.Tasks.Single(task => task.ShortId == "T1").EvidenceBy);

        var journal = Service.ReadJournal(Human, goalId, 200);
        var decision = journal.FindIndex(entry => entry.Kind == GoalJournalKinds.Decision && entry.Content.Contains("last activity"));
        var refused = journal.FindIndex(entry => entry.Kind == GoalJournalKinds.Gate && entry.Content.Contains("completion refused"));
        var sentBack = journal.FindIndex(entry => entry.Kind == GoalJournalKinds.Review && entry.Content.Contains("sent the goal back"));
        var completed = journal.FindIndex(entry => entry.Kind == GoalJournalKinds.StatusChange && entry.Content.Contains("-> Completed"));
        Assert.True(decision >= 0 && decision < refused && refused < sentBack && sentBack < completed, $"journal order: {decision}, {refused}, {sentBack}, {completed}");

        var chats = Service.ListConversations(Human, goalId).Select(link => link.StateId).ToList();
        Assert.Contains("chat-one", chats);
        Assert.Contains("chat-two", chats);
        Assert.Equal(goalId, Service.GetBinding("chat-two"));
    }

    [Fact]
    public async Task TheLoop_DrivesTheGoalToHandOver_ThenStopsItself_WithoutAskingAnyone()
    {
        var goal = Service.CreateGoal(Human, new GoalDraft
        {
            Description = "Tidy the search docs",
            WorkingFolder = "C:\\work",
            Tasks = { new GoalTaskDraft { Description = "Rewrite section 9" }, new GoalTaskDraft { Description = "Fix the table" } },
            Criteria = { Criterion("Reads well to Operator") }
        });
        var provider = new ScriptedProvider();
        var processor = new ConversationTurnProcessor(provider, new FixedTools(), new LlmConfig { Model = "scripted", MaxTokens = 4096 }, new AppConfig());
        IAutomatonControlService loop = new Automaton.Core.Services.AutomatonLoopService(NewService);
        var questionsAsked = 0;
        var chat = new ToolContext
        {
            ProjectId = ProjectA,
            SessionId = "loop-chat",
            Directory = "C:\\work",
            Messages = new List<Message> { new() { Id = "s", Role = "system", Content = "You are Automaton." } },
            AskQuestionCallback = _ =>
            {
                questionsAsked++;
                return Task.FromResult(new QuestionResponse());
            }
        };

        // What the model does on each automated turn. The last two turns record nothing.
        var script = new Queue<(string Tool, object Arguments)[]>(new[]
        {
            new (string, object)[] { ("goal_task", new { goalId = goal.Id, task = "T1", status = "doing" }), ("goal_task", new { goalId = goal.Id, task = "T1", status = "done", evidence = "section 9 rewritten" }) },
            new (string, object)[] { ("goal_task", new { goalId = goal.Id, task = "T2", status = "doing" }), ("goal_task", new { goalId = goal.Id, task = "T2", status = "done", evidence = "table fixed" }) },
            new (string, object)[] { ("goal_criterion", new { goalId = goal.Id, criterion = "C1", status = "unverified", evidence = "see SEARCH.md" }), ("goal_complete", new { goalId = goal.Id, summary = "Docs tidied." }) },
            Array.Empty<(string, object)>(),
            Array.Empty<(string, object)>()
        });

        Assert.True((await loop.StartAsync(chat, startedByHuman: true)).Success);
        var clock = DateTimeOffset.UtcNow;
        var turns = 0;
        var prompts = new List<string>();

        while (turns < 10)
        {
            clock = clock.AddSeconds(10);
            var injected = loop.TryBeginIteration(chat, clock);
            if (injected == null)
            {
                break;
            }

            turns++;
            prompts.Add(injected.Prompt);
            chat.Messages.Add(new Message { Id = Guid.NewGuid().ToString(), Role = "user", Content = injected.Prompt });
            provider.Script(script.Count > 0 ? script.Dequeue() : Array.Empty<(string, object)>());
            await processor.ProcessAsync(chat, new ConversationTurnProcessorHooks { EnforceToolUseGrounding = false });
            loop.CompleteIteration(chat, clock);
        }

        Assert.Equal(3, turns);
        Assert.False(loop.IsRunningFor(chat));
        Assert.Contains("handed over for your review", loop.GetStatus().StopReason);
        Assert.Equal(GoalStatus.AwaitingReview, Service.GetGoal(Human, goal.Id).Status);
        Assert.Equal(0, questionsAsked);

        // Each automated turn carried the goal status, attached to the injected prompt itself.
        var firstAutomated = provider.Requests.First().LastUserContent;
        Assert.StartsWith("[AUTOMATION]", firstAutomated);
        Assert.Contains("next runnable: T1 - Rewrite section 9", firstAutomated);
        Assert.All(prompts, prompt => Assert.DoesNotContain("goal-data", prompt));
        Assert.DoesNotContain(Service.GetGoal(Human, goal.Id).Tasks, task => task.Status == GoalTaskStatus.Blocked);
    }

    [Fact]
    public async Task AGoalProvenByItsChecks_IsFinishedByTheModelAlone_ButOnlyWithAFreshPass()
    {
        var goal = Service.CreateGoal(Human, new GoalDraft
        {
            Description = "Make the Core tests green",
            WorkingFolder = "C:\\work",
            Tasks = { new GoalTaskDraft { Description = "Fix the failing test" } },
            Criteria = { Criterion("Core tests pass", command: "dotnet test") }
        });
        var runs = 0;
        GoalToolServices.UseCheckRunner(() => new CountingRunner(() => runs++));
        try
        {
            var provider = new ScriptedProvider();
            var processor = new ConversationTurnProcessor(provider, new FixedTools(), new LlmConfig { Model = "scripted", MaxTokens = 4096 }, new AppConfig());
            var chat = new ToolContext
            {
                ProjectId = ProjectA,
                SessionId = "check-chat",
                Messages = new List<Message> { new() { Id = "u", Role = "user", Content = "Get the tests green." } }
            };

            // The model checks too early, then does the work, then claims to be finished.
            provider.Script(
                ("goal_check", new { goalId = goal.Id }),
                ("goal_task", new { goalId = goal.Id, task = "T1", status = "doing" }),
                ("goal_task", new { goalId = goal.Id, task = "T1", status = "done", evidence = "off-by-one in DateRangePredicate" }),
                ("goal_complete", new { goalId = goal.Id, summary = "Fixed." }),
                ("goal_check", new { goalId = goal.Id, criterion = "C1" }),
                ("goal_complete", new { goalId = goal.Id, summary = "Fixed the off-by-one; tests pass." }));
            await processor.ProcessAsync(chat, new ConversationTurnProcessorHooks { EnforceToolUseGrounding = false });

            var outputs = ToolOutputs(chat);
            Assert.Contains(outputs, output => output.Contains("C1 PASSED (exit 0)"));
            Assert.Contains(outputs, output => output.Contains("C1 was checked before the work last changed"));
            Assert.Contains(outputs, output => output == "Completed.");
            Assert.Equal(2, runs);

            var finished = Service.GetGoal(Human, goal.Id);
            Assert.Equal(GoalStatus.Completed, finished.Status);
            Assert.Equal(GoalProofSource.Check, finished.Criteria[0].MetBy);
            Assert.Equal(finished.WorkRevision, finished.Criteria[0].CheckedWorkRevision);
        }
        finally
        {
            GoalToolServices.UseCheckRunner(null);
        }
    }

    [Fact]
    public async Task AChatCreatedBeforeTheUpdate_IsToldToStartANewOne_InTheRequestItself()
    {
        CreateGoal();
        var provider = new ScriptedProvider();
        var processor = new ConversationTurnProcessor(provider, new FixedTools(onlyLegacy: true), new LlmConfig { Model = "scripted", MaxTokens = 4096 }, new AppConfig());
        var chat = new ToolContext
        {
            ProjectId = ProjectA,
            SessionId = "old-chat",
            Messages = new List<Message> { new() { Id = "u", Role = "user", Content = "Where were we?" } }
        };

        provider.Script();
        await processor.ProcessAsync(chat, new ConversationTurnProcessorHooks { EnforceToolUseGrounding = false });

        var sent = provider.Requests.Single();
        Assert.Contains("Start a new chat in this project", sent.LastUserContent);
        Assert.DoesNotContain("goal_task", sent.LastUserContent);
        Assert.DoesNotContain("goal_task", sent.ToolIds);
    }

    [Fact]
    public async Task ReportOutcome_IsOfferedOnlyToDirectorWorkers_AndRefusesAnyoneElse()
    {
        var provider = new ScriptedProvider();
        var processor = new ConversationTurnProcessor(provider, new FixedTools(), new LlmConfig { Model = "scripted", MaxTokens = 4096 }, new AppConfig());

        foreach (var agent in new[] { "desktop", GoalTrackingService.WorkerAgent })
        {
            var chat = new ToolContext { Agent = agent, SessionId = $"s-{agent}", Messages = new List<Message> { new() { Id = "u", Role = "user", Content = "Hello" } } };
            provider.Script();
            await processor.ProcessAsync(chat, new ConversationTurnProcessorHooks { EnforceToolUseGrounding = false });
        }

        Assert.DoesNotContain("report_outcome", provider.Requests[0].ToolIds);
        Assert.Contains("goal_task", provider.Requests[0].ToolIds);
        Assert.Contains("report_outcome", provider.Requests[1].ToolIds);

        var refused = await new ReportOutcomeTool().ExecuteAsync("{\"result\":\"done\",\"summary\":\"All finished.\"}", new ToolContext { Agent = "desktop", SessionId = "chat-1" });
        Assert.Equal("Refused", refused.Title);

        var notRunning = await new ReportOutcomeTool().ExecuteAsync("{\"result\":\"done\",\"summary\":\"All finished.\"}", new ToolContext { Agent = GoalTrackingService.WorkerAgent, SessionId = "nobody" });
        Assert.Equal("Refused", notRunning.Title);
    }

    [Fact]
    public async Task AChatOutsideAnyProject_GetsNoDigest()
    {
        CreateGoal();
        var provider = new ScriptedProvider();
        var processor = new ConversationTurnProcessor(provider, new FixedTools(), new LlmConfig { Model = "scripted", MaxTokens = 4096 }, new AppConfig());
        var chat = new ToolContext { SessionId = "loose", Messages = new List<Message> { new() { Id = "u", Role = "user", Content = "Hello" } } };

        provider.Script();
        await processor.ProcessAsync(chat, new ConversationTurnProcessorHooks { EnforceToolUseGrounding = false });

        Assert.Equal("Hello", provider.Requests.Single().LastUserContent);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static List<string> ToolOutputs(ToolContext chat)
    {
        return chat.Messages
            .Where(message => message.Role == "tool")
            .SelectMany(message => message.Parts.Select(part => part.State?.Output).Append(message.Content))
            .Where(output => !string.IsNullOrEmpty(output))
            .Select(output => output!)
            .ToList();
    }

    private static string LastToolOutput(ToolContext chat)
    {
        return string.Join("\n", ToolOutputs(chat).TakeLast(2));
    }

    private sealed record RecordedRequest(string LastUserContent, List<string> ToolIds);

    private sealed class CountingRunner : IGoalCheckRunner
    {
        private readonly Action _onRun;

        public CountingRunner(Action onRun)
        {
            _onRun = onRun;
        }

        public Task<GoalCheckExecution> RunAsync(string command, string workingFolder, TimeSpan timeout, CancellationToken cancellationToken)
        {
            _onRun();
            return Task.FromResult(new GoalCheckExecution { ExitCode = 0, OutputTail = "Passed!  - Failed: 0, Passed: 415", Duration = TimeSpan.FromSeconds(48) });
        }
    }

    /// <summary>
    /// Plays one scripted tool call per request, then answers in words. Records what each
    /// request carried at the moment it was sent.
    /// </summary>
    private sealed class ScriptedProvider : IAIProvider
    {
        private readonly Queue<(string Tool, object Arguments)> _calls = new();
        private int _callNumber;

        public string Id => "scripted";

        public List<RecordedRequest> Requests { get; } = new();

        public void Script(params (string Tool, object Arguments)[] calls)
        {
            _calls.Clear();
            foreach (var call in calls)
            {
                _calls.Enqueue(call);
            }
        }

        public Task<AIResponse> GenerateResponseAsync(
            List<Message> messages,
            Dictionary<string, JsonSchema> tools,
            string model,
            double? temperature = null,
            int? maxTokens = null,
            CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null,
            RawStreamRecorder? rawStreamRecorder = null)
        {
            var lastUser = messages.LastOrDefault(message => message.Role == "user")?.Content ?? string.Empty;
            Requests.Add(new RecordedRequest(lastUser, tools.Keys.ToList()));

            if (_calls.Count == 0)
            {
                return Task.FromResult(new AIResponse { Text = "Understood.", FinishReason = "stop" });
            }

            var (tool, arguments) = _calls.Dequeue();
            _callNumber++;
            return Task.FromResult(new AIResponse
            {
                Text = string.Empty,
                FinishReason = "tool_calls",
                ToolCalls = new List<ToolCallRequest>
                {
                    new() { Id = $"call-{_callNumber}", Tool = tool, Arguments = JsonSerializer.Serialize(arguments) }
                }
            });
        }
    }

    /// <summary>A registry with a fixed tool list, as a chat's tool list is fixed.</summary>
    private sealed class FixedTools : IToolRegistry
    {
        private readonly Dictionary<string, ITool> _tools;

        public FixedTools(bool onlyLegacy = false)
        {
            var tools = new List<ITool> { new SetGoalsTool(), new GetGoalsTool(), new UpdateGoalsTool(), new DeleteGoalsTool() };
            if (!onlyLegacy)
            {
                tools.AddRange(new ITool[]
                {
                    new GoalStatusTool(), new GoalFocusTool(), new GoalTaskTool(), new GoalTaskEditTool(), new GoalCriterionTool(),
                    new GoalCriterionEditTool(), new GoalCheckTool(), new GoalNoteTool(), new GoalJournalTool(), new GoalCompleteTool(), new ReportOutcomeTool()
                });
            }

            _tools = tools.ToDictionary(tool => tool.Id, StringComparer.OrdinalIgnoreCase);
        }

        public Task RegisterAsync(ITool tool)
        {
            _tools[tool.Id] = tool;
            return Task.CompletedTask;
        }

        public Task<bool> UnregisterAsync(string toolId)
        {
            return Task.FromResult(_tools.Remove(toolId));
        }

        public Task<ITool?> GetToolAsync(string toolId)
        {
            return Task.FromResult(_tools.TryGetValue(toolId, out var tool) ? tool : null);
        }

        public Task<List<string>> GetToolIdsAsync()
        {
            return Task.FromResult(_tools.Keys.ToList());
        }

        public Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null)
        {
            return Task.FromResult(_tools.Values.Select(tool => new ToolDefinition { Id = tool.Id, Description = tool.Description, Parameters = tool.Parameters }).ToList());
        }
    }
}
