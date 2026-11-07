using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.GroupChat;
using Automaton.Core.Streaming;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests.GroupChat;

/// <summary>Group chats (MULTICHAT.md): the store, the rounds, assignments and agent members.</summary>
public sealed class GroupChatServiceTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "automaton-group-chat-tests", Guid.NewGuid().ToString("N"));
    private readonly ConfigDatabase _database;
    private readonly ConfigDatabaseGroupChatStore _store;
    private readonly FakeRunner _runner = new();
    private readonly List<GroupWorkChatSeed> _seeds = new();
    private readonly GroupChatService _service;

    public GroupChatServiceTests()
    {
        _database = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        _store = new ConfigDatabaseGroupChatStore(_database);
        _service = new GroupChatService(_store, () => _runner, seedWorkChat: seed =>
        {
            lock (_seeds)
            {
                _seeds.Add(seed);
            }

            return Task.CompletedTask;
        });
    }

    public void Dispose()
    {
        _service.Dispose();
        _database.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // --------------------------------------------------------------- store

    [Fact]
    public void Messages_get_consecutive_seq_numbers_per_group()
    {
        var a = _service.CreateGroup("Alpha", _directory);
        var b = _service.CreateGroup("beta", _directory);

        var first = _store.AppendMessage(a.Id, GroupAuthors.Operator, GroupMessageKind.Chat, null, "one", null, DateTimeOffset.UtcNow);
        var second = _store.AppendMessage(a.Id, GroupAuthors.Operator, GroupMessageKind.Chat, null, "two", null, DateTimeOffset.UtcNow);
        var other = _store.AppendMessage(b.Id, GroupAuthors.Operator, GroupMessageKind.Chat, null, "elsewhere", null, DateTimeOffset.UtcNow);

        Assert.Equal("alpha", a.Name);
        Assert.Equal(1, first.Seq);
        Assert.Equal(2, second.Seq);
        Assert.Equal(1, other.Seq);
        Assert.Equal(2, _store.LatestSeq(a.Id));
        Assert.Equal(new[] { "two" }, _store.ListMessagesAfter(a.Id, 1, 10).Select(message => message.Text));
    }

    [Fact]
    public void A_restart_marks_assignments_left_running_as_interrupted()
    {
        var group = _service.CreateGroup("g", _directory);
        _store.InsertAssignment(new GroupAssignmentInfo("a1", group.Id, "m1", "msg", "work", GroupAssignmentStatus.Running, DateTimeOffset.UtcNow, null, null));

        using var restarted = new GroupChatService(_store, () => _runner, seedWorkChat: _ => Task.CompletedTask);

        Assert.Equal(GroupAssignmentStatus.Interrupted, _store.FindAssignment("a1")!.Status);
        Assert.Empty(restarted.BusyMemberIds(group.Id));
    }

    [Fact]
    public void Member_names_are_unique_and_cannot_be_reserved_words()
    {
        var group = _service.CreateGroup("g", _directory);
        _service.AddModelMember(group.Id, "Qwen", "local", "qwen3", null);

        Assert.Throws<ArgumentException>(() => _service.AddModelMember(group.Id, "qwen", "local", "qwen3", null));
        Assert.Throws<ArgumentException>(() => _service.AddModelMember(group.Id, "Operator", "local", "qwen3", null));
        Assert.Throws<ArgumentException>(() => _service.AddModelMember(group.Id, "two words", "local", "qwen3", null));
    }

    // ------------------------------------------------------------ mentions

    [Fact]
    public void Leading_mentions_are_split_from_the_body()
    {
        var members = new[] { Member("q", "Qwen"), Member("d", "DeepseekFlash") };

        var parse = GroupMentions.Parse("@Qwen and @deepseekflash, please compare the prices. cc @Qwen", members);

        Assert.Equal(new[] { "Qwen", "DeepseekFlash" }, parse.Leading.Select(member => member.Name));
        Assert.Equal(new[] { "Qwen", "DeepseekFlash" }, parse.Addressed.Select(member => member.Name));
        Assert.Equal("please compare the prices. cc @Qwen", parse.Body);
    }

    [Fact]
    public void A_mention_mid_sentence_only_addresses()
    {
        var members = new[] { Member("q", "Qwen") };

        var parse = GroupMentions.Parse("what do you think, @Qwen?", members);

        Assert.Empty(parse.Leading);
        Assert.Single(parse.Addressed);
        Assert.Empty(GroupMentions.Parse("mail me at alex@Qwen.com", members).Addressed);
    }

    // ------------------------------------------------------------ the view

    [Fact]
    public void A_member_sees_its_own_messages_as_assistant_and_others_tagged()
    {
        var self = Member("q", "Qwen");
        var other = Member("d", "Deep");
        var group = new GroupChatInfo("g", "pricing", "C:\\work", 3, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var messages = new[]
        {
            Line(1, GroupAuthors.Operator, GroupMessageKind.Chat, "what is cheaper?"),
            Line(2, "d", GroupMessageKind.Chat, "Flash, by 3x"),
            Line(3, "q", GroupMessageKind.Chat, "agreed"),
            Line(4, "d", GroupMessageKind.Tool, "▸ webfetch https://example.com/prices\nwith a long tail"),
            Line(5, "q", GroupMessageKind.Tool, "▸ read my own step")
        };

        var request = GroupTranscriptView.Build(new GroupViewInput(group, new[] { self, other }, new HashSet<string> { "d" }, self, messages, 32768, 4096, "Your turn."));

        Assert.Equal("system", request[0].Role);
        Assert.Contains("You are Qwen", request[0].Content);
        Assert.Contains("Deep (model m, busy on an assignment)", request[0].Content);
        Assert.Equal(new[] { "system", "user", "assistant", "user" }, request.Select(message => message.Role));
        Assert.Equal("[Operator] what is cheaper?\n\n[Deep] Flash, by 3x", request[1].Content);
        Assert.Equal("agreed", request[2].Content);
        Assert.StartsWith("[Deep working] ▸ webfetch https://example.com/prices with a long tail", request[3].Content);
        Assert.DoesNotContain("my own step", request[3].Content);
        Assert.EndsWith("[Automaton] Your turn.", request[3].Content);
    }

    [Fact]
    public void Old_lines_are_dropped_to_fit_but_Operators_latest_stays()
    {
        var self = Member("q", "Qwen");
        var group = new GroupChatInfo("g", "g", "C:\\work", 3, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var messages = new List<GroupMessageInfo> { Line(1, GroupAuthors.Operator, GroupMessageKind.Chat, "the question") };
        for (var index = 0; index < 400; index++)
        {
            messages.Add(Line(index + 2, "d", GroupMessageKind.Chat, new string('x', 400)));
        }

        var request = GroupTranscriptView.Build(new GroupViewInput(group, new[] { self, Member("d", "Deep") }, new HashSet<string>(), self, messages, 8192, 1024, "Go."));

        var text = string.Join("\n", request.Select(message => message.Content));
        Assert.Contains("earlier message(s) are not shown", text);
        Assert.Contains("[Operator] the question", text);
        Assert.True(CompressionSupport.EstimateTokens(request) < 8192);
    }

    // ---------------------------------------------------------- discussion

    [Fact]
    public async Task Chat_members_answer_in_turn_and_a_round_of_passes_ends_it()
    {
        var group = _service.CreateGroup("g", _directory);
        var qwen = _service.AddModelMember(group.Id, "Qwen", "local", "qwen3", null);
        var deep = _service.AddModelMember(group.Id, "Deep", "cloud", "deepseek", null);
        _runner.Turns = request => request.Turn.MayPass && request.Messages.Any(message => message.Content.Contains("Round 2"))
            ? GroupTurnResult.Pass()
            : GroupTurnResult.Reply($"{request.MemberName} says hi");

        _service.PostFromOperator(group.Id, "hello all");
        await WaitUntil(() => !_service.IsDiscussing(group.Id) && _runner.GroupTurns.Count >= 4);

        var chat = Chat(group.Id);
        Assert.Equal(new[] { "Operator: hello all", "Qwen: Qwen says hi", "Deep: Deep says hi" }, chat);
        Assert.Equal(new[] { "Qwen", "Deep", "Qwen", "Deep" }, _runner.GroupTurns.Select(turn => turn.MemberName));

        // Deep saw Qwen's reply from the same round before answering.
        Assert.Contains("[Qwen] Qwen says hi", string.Join("\n", _runner.GroupTurns[1].Messages.Select(message => message.Content)));
        Assert.Equal(qwen.Id, _runner.GroupTurns[0].MemberId);
        Assert.Equal(deep.Id, _runner.GroupTurns[1].MemberId);
    }

    [Fact]
    public async Task An_addressed_quiet_member_must_answer_first_and_others_follow()
    {
        var group = _service.CreateGroup("g", _directory);
        _service.AddModelMember(group.Id, "Qwen", "local", "qwen3", null);
        var deep = _service.AddModelMember(group.Id, "Deep", "cloud", "deepseek", null);
        _service.SetMode(deep.Id, GroupMemberMode.Quiet);
        _runner.Turns = request => request.Turn.MayPass ? GroupTurnResult.Pass() : GroupTurnResult.Reply("here");

        _service.PostFromOperator(group.Id, "what do you think, @Deep?");
        await WaitUntil(() => !_service.IsDiscussing(group.Id) && _runner.GroupTurns.Count >= 2);

        Assert.Equal("Deep", _runner.GroupTurns[0].MemberName);
        Assert.False(_runner.GroupTurns[0].Turn.MayPass);
        Assert.DoesNotContain(GroupChatToolPolicy.PassToolId, _runner.GroupTurns[0].Turn.AllowedToolIds);
        Assert.Equal("Qwen", _runner.GroupTurns[1].MemberName);
        Assert.True(_runner.GroupTurns[1].Turn.MayPass);

        // Round 2: Deep is quiet again, and Qwen passed, so only Qwen is asked and it ends.
        Assert.Equal(new[] { "Deep", "Qwen", "Qwen" }, _runner.GroupTurns.Select(turn => turn.MemberName));
    }

    [Fact]
    public async Task The_round_cap_ends_a_discussion_that_never_quietens()
    {
        var group = _service.UpdateGroup(_service.CreateGroup("g", _directory).Id, null, null, 2);
        _service.AddModelMember(group.Id, "Qwen", "local", "qwen3", null);
        _service.AddModelMember(group.Id, "Deep", "cloud", "deepseek", null);
        _runner.Turns = request => GroupTurnResult.Reply("more");

        _service.PostFromOperator(group.Id, "argue");
        await WaitUntil(() => !_service.IsDiscussing(group.Id) && _runner.GroupTurns.Count >= 4);
        await Task.Delay(200);

        Assert.Equal(4, _runner.GroupTurns.Count);
    }

    [Fact]
    public async Task Operator_posting_again_cancels_the_running_discussion()
    {
        var group = _service.CreateGroup("g", _directory);
        _service.AddModelMember(group.Id, "Qwen", "local", "qwen3", null);
        _service.AddModelMember(group.Id, "Deep", "cloud", "deepseek", null);
        var hold = new TaskCompletionSource();
        _runner.TurnsAsync = async (request, token) =>
        {
            if (request.Messages.Any(message => message.Content.Contains("first")) && !request.Messages.Any(message => message.Content.Contains("second")))
            {
                await hold.Task.WaitAsync(token);
            }

            return GroupTurnResult.Pass();
        };

        _service.PostFromOperator(group.Id, "first");
        await WaitUntil(() => _runner.GroupTurns.Count == 1);
        _service.PostFromOperator(group.Id, "second");
        await WaitUntil(() => !_service.IsDiscussing(group.Id) && _runner.GroupTurns.Count >= 3);

        Assert.True(_runner.CancelledGroupTurns >= 1);
        Assert.Equal(new[] { "Qwen", "Qwen", "Deep" }, _runner.GroupTurns.Select(turn => turn.MemberName));
    }

    [Fact]
    public async Task A_failing_member_is_reported_and_the_round_carries_on()
    {
        var group = _service.CreateGroup("g", _directory);
        _service.AddModelMember(group.Id, "Qwen", "local", "qwen3", null);
        _service.AddModelMember(group.Id, "Deep", "cloud", "deepseek", null);
        _runner.Turns = request => request.MemberName == "Qwen"
            ? throw new InvalidOperationException("provider down")
            : request.Turn.MayPass && request.Messages.Any(message => message.Content.Contains("Round 2")) ? GroupTurnResult.Pass() : GroupTurnResult.Reply("fine");

        _service.PostFromOperator(group.Id, "hi");
        await WaitUntil(() => !_service.IsDiscussing(group.Id) && _runner.GroupTurns.Count >= 3);

        var lines = _service.LatestMessages(group.Id, 50);
        Assert.Contains(lines, message => message.Kind == GroupMessageKind.System && message.Text.Contains("Qwen could not answer: provider down"));
        Assert.Contains(lines, message => message.Kind == GroupMessageKind.Chat && message.Text == "fine");
    }

    // --------------------------------------------------------- assignments

    [Fact]
    public async Task An_assignment_runs_in_the_members_work_chat_and_posts_its_outcome()
    {
        var group = _service.CreateGroup("g", _directory);
        var qwen = _service.AddModelMember(group.Id, "Qwen", "local", "qwen3", "high");
        _service.AddModelMember(group.Id, "Deep", "cloud", "deepseek", null);
        _runner.Turns = _ => GroupTurnResult.Pass();
        var hold = new TaskCompletionSource();
        _runner.Work = async (call, onDelta, onEvent, token) =>
        {
            onDelta("Looking at the prices.");
            onEvent(new RemoteConversationStreamEvent { Kind = "tool_call_started", ToolName = "webfetch", ToolArguments = new Dictionary<string, object> { ["url"] = "https://example.com" } });
            onEvent(new RemoteConversationStreamEvent { Kind = "tool_call_completed", ToolName = "webfetch", ToolResult = new ToolResult { Output = "prices page" } });
            await hold.Task.WaitAsync(token);
            onDelta("Flash is cheaper.");
            return "Flash is cheaper.";
        };

        var result = _service.PostFromOperator(group.Id, "@Qwen ok, you work it out");
        Assert.True(result.Accepted);
        Assert.Equal(GroupMessageKind.Assignment, result.Message!.Kind);
        await WaitUntil(() => _runner.WorkCalls.Count == 1);

        Assert.True(_service.IsBusy(qwen.Id));
        var call = _runner.WorkCalls[0];
        Assert.Equal($"groups/{group.Id}/{qwen.Id}", call.StateId);
        Assert.Contains("Your assignment:\nok, you work it out", call.Message);
        var seed = Assert.Single(_seeds);
        Assert.Equal(("local", "qwen3", "high"), (seed.ProviderKey, seed.ModelId, seed.ReasoningEffort));

        // The discussion that followed did not ask the busy worker.
        await WaitUntil(() => !_service.IsDiscussing(group.Id));
        Assert.DoesNotContain(_runner.GroupTurns, turn => turn.MemberName == "Qwen");

        hold.SetResult();
        await WaitUntil(() => !_service.IsBusy(qwen.Id));

        var lines = _service.LatestMessages(group.Id, 50).Where(message => message.AuthorId == qwen.Id).ToList();
        Assert.Equal(new[] { GroupMessageKind.Work, GroupMessageKind.Tool, GroupMessageKind.Outcome }, lines.Select(message => message.Kind));
        Assert.Equal("Looking at the prices.", lines[0].Text);
        Assert.Equal("✓ webfetch https://example.com", lines[1].Text);
        Assert.Contains("prices page", lines[1].Detail);
        Assert.Equal("Flash is cheaper.", lines[2].Text);
        Assert.Equal(GroupAssignmentStatus.Done, _store.FindAssignment(result.AssignmentIds[0])!.Status);
    }

    [Fact]
    public async Task Stop_ends_an_assignment_as_stopped()
    {
        var group = _service.CreateGroup("g", _directory);
        var qwen = _service.AddModelMember(group.Id, "Qwen", "local", "qwen3", null);
        _runner.Work = async (_, _, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return "never";
        };

        var result = _service.PostFromOperator(group.Id, "@Qwen do something long");
        await WaitUntil(() => _runner.WorkCalls.Count == 1);

        Assert.True(_service.StopAssignment(qwen.Id));
        await WaitUntil(() => !_service.IsBusy(qwen.Id));

        Assert.Equal(GroupAssignmentStatus.Stopped, _store.FindAssignment(result.AssignmentIds[0])!.Status);
        Assert.Contains(_service.LatestMessages(group.Id, 20), message => message.Kind == GroupMessageKind.Outcome && message.Text == "Stopped by Operator.");
    }

    [Fact]
    public async Task Speaking_to_a_busy_worker_queues_its_next_message_in_the_same_assignment()
    {
        var group = _service.CreateGroup("g", _directory);
        var qwen = _service.AddModelMember(group.Id, "Qwen", "local", "qwen3", null);
        var hold = new TaskCompletionSource();
        _runner.Work = async (call, _, _, token) =>
        {
            if (call.Message.Contains("Your assignment"))
            {
                await hold.Task.WaitAsync(token);
                return "first part done";
            }

            return "adjusted as asked";
        };

        var result = _service.PostFromOperator(group.Id, "@Qwen build it");
        await WaitUntil(() => _runner.WorkCalls.Count == 1);
        var second = _service.PostFromOperator(group.Id, "@Qwen use blue, not red");

        Assert.Equal(GroupMessageKind.Chat, second.Message!.Kind);
        Assert.Empty(second.AssignmentIds);
        hold.SetResult();
        await WaitUntil(() => !_service.IsBusy(qwen.Id));

        Assert.Equal(2, _runner.WorkCalls.Count);
        Assert.Contains("use blue, not red", _runner.WorkCalls[1].Message);
        Assert.Equal("adjusted as asked", _store.FindAssignment(result.AssignmentIds[0])!.Outcome);
    }

    [Fact]
    public async Task A_worker_permission_prompt_waits_for_Operator_in_the_channel()
    {
        var group = _service.CreateGroup("g", _directory);
        var qwen = _service.AddModelMember(group.Id, "Qwen", "local", "qwen3", null);
        var allowed = false;
        _runner.Work = async (call, _, _, _) =>
        {
            await call.AskPermission!(new PermissionRequest { Permission = "bash", Patterns = { "rm -rf build" } });
            allowed = true;
            return "cleaned";
        };

        _service.PostFromOperator(group.Id, "@Qwen clean the build");
        await WaitUntil(() => _service.PendingInteractions(group.Id).Count == 1);
        var card = _service.PendingInteractions(group.Id)[0];
        Assert.Equal("permission", card.Kind);
        Assert.Contains("rm -rf build", card.Prompt);

        Assert.True(_service.AnswerInteraction(card.Id, GroupChatService.AllowAnswer));
        await WaitUntil(() => !_service.IsBusy(qwen.Id));
        Assert.True(allowed);
        Assert.Empty(_service.PendingInteractions(group.Id));
    }

    // -------------------------------------------------------------- agents

    [Fact]
    public async Task An_agent_takes_its_turn_through_wait_and_post()
    {
        var group = _service.CreateGroup("g", _directory);
        var created = _service.AddAgentMember(group.Id, "Claude");
        var agent = _service.AuthenticateAgent(created.Token)!;
        Assert.Null(_service.AuthenticateAgent("agt_wrong"));
        Assert.Null(_store.FindMemberByTokenHash(created.Token));

        var early = _service.AgentPost(agent, "me first");
        Assert.False(early.Ok);

        var since = _store.LatestSeq(group.Id);
        _service.PostFromOperator(group.Id, "Claude, thoughts?");
        var wait = await _service.AgentWaitAsync(agent, since, TimeSpan.FromSeconds(5), CancellationToken.None);
        if (wait.YourTurn != GroupChatService.TurnReply)
        {
            wait = await _service.AgentWaitAsync(agent, wait.LatestSeq, TimeSpan.FromSeconds(5), CancellationToken.None);
        }

        Assert.Equal(GroupChatService.TurnReply, wait.YourTurn);
        Assert.Equal(1, wait.Round);
        Assert.True(_service.AgentPost(agent, "[Claude] looks good").Ok);
        await WaitUntil(() => !_service.IsDiscussing(group.Id) || _service.Activity(group.Id).ContainsKey(agent.Id));

        Assert.Contains("Claude: looks good", Chat(group.Id));
    }

    [Fact]
    public async Task An_agent_hears_of_its_assignment_reports_work_and_finishes_it()
    {
        var group = _service.CreateGroup("g", _directory);
        var created = _service.AddAgentMember(group.Id, "Codex");
        var agent = _service.AuthenticateAgent(created.Token)!;
        var since = _store.LatestSeq(group.Id);

        var posted = _service.PostFromOperator(group.Id, "@Codex write the tests");
        var wait = await _service.AgentWaitAsync(agent, since, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(GroupChatService.TurnAssignment, wait.YourTurn);
        Assert.Equal("write the tests", wait.Assignment!.Text);
        Assert.True(_service.IsBusy(agent.Id));
        Assert.False(_service.AgentWork(agent, "not-mine", "x").Ok);
        Assert.True(_service.AgentWork(agent, wait.Assignment.Id, "added 3 tests").Ok);
        Assert.True(_service.AgentDone(agent, wait.Assignment.Id, "All green.", failed: false).Ok);
        Assert.False(_service.AgentDone(agent, wait.Assignment.Id, "again", failed: false).Ok);

        Assert.False(_service.IsBusy(agent.Id));
        Assert.Equal(GroupAssignmentStatus.Done, _store.FindAssignment(posted.AssignmentIds[0])!.Status);
        var lines = _service.LatestMessages(group.Id, 20).Where(message => message.AuthorId == agent.Id).Select(message => (message.Kind, message.Text));
        Assert.Equal(new[] { (GroupMessageKind.Work, "added 3 tests"), (GroupMessageKind.Outcome, "All green.") }, lines);

        await WaitUntil(() => !_service.IsDiscussing(group.Id));
    }

    [Fact]
    public async Task An_agent_that_was_never_connected_is_skipped_in_rounds()
    {
        var group = _service.CreateGroup("g", _directory);
        _service.AddAgentMember(group.Id, "Claude");
        _service.AddModelMember(group.Id, "Qwen", "local", "qwen3", null);
        _runner.Turns = _ => GroupTurnResult.Pass();

        _service.PostFromOperator(group.Id, "anyone?");
        await WaitUntil(() => !_service.IsDiscussing(group.Id) && _runner.GroupTurns.Count >= 1);

        Assert.Equal(new[] { "Qwen" }, _runner.GroupTurns.Select(turn => turn.MemberName));
    }

    // -------------------------------------------------------------- helpers

    private List<string> Chat(string groupId)
    {
        var names = _service.ListMembers(groupId).ToDictionary(member => member.Id, member => member.Name);
        return _service.LatestMessages(groupId, 100)
            .Where(message => message.Kind is GroupMessageKind.Chat or GroupMessageKind.Assignment)
            .Select(message => $"{GroupTranscriptView.AuthorName(message.AuthorId, names)}: {message.Text}")
            .ToList();
    }

    private static GroupMemberInfo Member(string id, string name) =>
        new(id, "g", name, GroupMemberKind.Model, "p", "m", null, GroupMemberMode.Chat, 0, null, null, null);

    private static GroupMessageInfo Line(long seq, string author, GroupMessageKind kind, string text) =>
        new(Guid.NewGuid().ToString("N"), "g", seq, author, kind, null, text, null, DateTimeOffset.UtcNow);

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition was not met in time.");
            }

            await Task.Delay(20);
        }
    }

    private sealed class FakeRunner : IRemoteConversationService
    {
        public sealed record WorkCall(string StateId, string Message, Func<PermissionRequest, Task>? AskPermission);

        private readonly List<GroupTurnRequest> _groupTurns = new();
        private readonly List<WorkCall> _workCalls = new();
        private int _cancelled;

        public Func<GroupTurnRequest, GroupTurnResult> Turns { get; set; } = _ => GroupTurnResult.Pass();

        public Func<GroupTurnRequest, CancellationToken, Task<GroupTurnResult>>? TurnsAsync { get; set; }

        public Func<WorkCall, Action<string>, Action<RemoteConversationStreamEvent>, CancellationToken, Task<string>> Work { get; set; } =
            (_, _, _, _) => Task.FromResult("done");

        public IReadOnlyList<GroupTurnRequest> GroupTurns
        {
            get
            {
                lock (_groupTurns)
                {
                    return _groupTurns.ToArray();
                }
            }
        }

        public IReadOnlyList<WorkCall> WorkCalls
        {
            get
            {
                lock (_workCalls)
                {
                    return _workCalls.ToArray();
                }
            }
        }

        public int CancelledGroupTurns => Volatile.Read(ref _cancelled);

        public async Task<GroupTurnResult> RunGroupTurnAsync(GroupTurnRequest request, Action<string>? onTextDelta = null,
            Action<RemoteConversationStreamEvent>? onStreamEvent = null, CancellationToken cancellationToken = default)
        {
            lock (_groupTurns)
            {
                _groupTurns.Add(request);
            }

            try
            {
                return TurnsAsync != null ? await TurnsAsync(request, cancellationToken) : Turns(request);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _cancelled);
                throw;
            }
        }

        public async Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(string stateId, string displayName, string fallbackWorkingDirectory,
            string userMessage, Action<string>? onTextDelta = null, Action<RemoteConversationStreamEvent>? onStreamEvent = null,
            Func<PermissionRequest, Task>? askPermission = null, Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null,
            string? calendarTaskId = null, RawStreamRecorder? rawStreamRecorder = null, IReadOnlyList<ChatAttachment>? attachments = null,
            CancellationToken cancellationToken = default)
        {
            var call = new WorkCall(stateId, userMessage, askPermission);
            lock (_workCalls)
            {
                _workCalls.Add(call);
            }

            var final = await Work(call, delta => onTextDelta?.Invoke(delta), streamEvent => onStreamEvent?.Invoke(streamEvent), cancellationToken);
            return new RemoteConversationTranscript
            {
                StateId = stateId,
                Messages = new List<RemoteConversationTranscriptMessage>
                {
                    new() { Id = "u", Role = "user", Content = userMessage },
                    new() { Id = "a", Role = "assistant", Content = final }
                }
            };
        }

        public Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void ClearConversation(string stateId)
        {
        }
    }
}
