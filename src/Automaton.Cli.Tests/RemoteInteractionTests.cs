using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class RemoteInteractionTests
{
    private readonly SessionInputBody _input = new() { Text = "test" };
    private readonly List<(string Peer, string Id, bool Granted)> _permissions = [];
    private readonly List<QuestionResponse> _answers = [];
    private int _shown;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exact_query_can_answer_a_prompt_even_with_a_synchronous_transport(bool early)
    {
        using var bridge = Bridge();
        await bridge.RunAsync("peer", _input, _ =>
        {
            var prompt = Prompt("peer", "query", "permission");
            if (early) bridge.OnInbound(null, prompt);
            Outbound(bridge, "query");
            if (!early) bridge.OnInbound(null, prompt);
            bridge.OnInbound(null, prompt); // duplicate cannot ask or reply twice
            return Task.FromResult(0);
        }, default);
        Assert.Equal(1, _shown);
        Assert.Equal(("peer", "permission", true), Assert.Single(_permissions));
    }

    [Theory]
    [InlineData("other", "query", "local")]
    [InlineData("peer", "old-query", "local")]
    [InlineData("peer", "query", "other-target")]
    public async Task Wrong_peer_stale_turn_or_wrong_target_never_shows_a_prompt(string peer, string parent, string target)
    {
        using var bridge = Bridge();
        await bridge.RunAsync("peer", _input, _ =>
        {
            Outbound(bridge, "query");
            bridge.OnInbound(null, Prompt(peer, parent, "permission", target));
            return Task.FromResult(0);
        }, default);
        Assert.Equal(0, _shown);
        Assert.All(_permissions, reply => Assert.False(reply.Granted));
    }

    [Fact]
    public async Task Cancellation_cannot_turn_a_late_answer_into_approval()
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var bridge = Bridge((_, _) => { shown.TrySetResult(); return answer.Task; });
        using var cancel = new CancellationTokenSource();
        var running = bridge.RunAsync("peer", _input, async token =>
        {
            Outbound(bridge, "query");
            bridge.OnInbound(null, Prompt("peer", "query", "permission"));
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }, cancel.Token);
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancel.Cancel();
        answer.TrySetResult(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(Assert.Single(_permissions).Granted);
    }

    [Fact]
    public async Task Questions_preserve_choices_and_multiselect_and_reject_orphan_prompts()
    {
        using var bridge = Bridge();
        var prompt = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "peer",
            new SessionEventBody { Stream = "question_request", Chunk = System.Text.Json.JsonSerializer.Serialize(new RemoteQuestionRequestBody
            {
                RequestId = "question", Request = new QuestionRequest { Question = "Which?", MultiSelect = true,
                    Options = [new QuestionChoice { Label = "One", Description = "Detail" }] }
            }) }, "local", "query");
        await bridge.RunAsync("peer", _input, _ =>
        {
            Outbound(bridge, "query");
            bridge.OnInbound(null, prompt);
            return Task.FromResult(0);
        }, default);
        Assert.Equal("One", Assert.Single(_answers).Answer);
        prompt = Prompt("peer", "query", "orphan");
        bridge.OnInbound(null, prompt);
        Assert.False(Assert.Single(_permissions).Granted);
    }

    [Fact]
    public async Task Negotiated_close_cancels_only_its_active_prompt_and_allows_the_queued_prompt_and_turn_to_continue()
    {
        _input.PromptProtocolVersion = 1;
        using var queue = new CliInteractionQueue(); var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var cancelled = false;
        using var bridge = new CliRemoteInteractionBridge("local", (text, token) => queue.RunAsync(async ct =>
        {
            if (text.Contains("first", StringComparison.Ordinal)) { first.TrySetResult(); try { await Task.Delay(Timeout.Infinite, ct); } finally { cancelled = true; } }
            return true;
        }, token), (_, _) => Task.FromResult(QuestionResponse.Unanswered()),
            (peer, id, granted) => { _permissions.Add((peer, id, granted)); if (id == "second") second.TrySetResult(); }, (_, _, _) => { });
        var finish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = bridge.RunAsync("peer", _input, _ =>
        {
            Outbound(bridge, "query");
            bridge.OnInbound(null, Prompt("peer", "query", "first", pattern: "first"));
            bridge.OnInbound(null, Prompt("peer", "query", "second", pattern: "second"));
            return finish.Task;
        }, default);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(3)); bridge.OnInbound(null, Closed("peer", "query", "first"));
        await second.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.True(cancelled); Assert.False(running.IsCompleted);
        Assert.Equal(("peer", "second", true), Assert.Single(_permissions));
        finish.SetResult(7); Assert.Equal(7, await running);
    }

    [Theory]
    [InlineData("other", "query", "local", "permission", 1)]
    [InlineData("peer", "old-query", "local", "permission", 1)]
    [InlineData("peer", "query", "other", "permission", 1)]
    [InlineData("peer", "query", "local", "question", 1)]
    [InlineData("peer", "query", "local", "permission", 2)]
    public async Task Wrong_peer_turn_target_kind_or_version_cannot_close_an_active_prompt(string peer, string parent, string target, string kind, int version)
    {
        _input.PromptProtocolVersion = 1; var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken promptToken = default; using var bridge = Bridge((_, token) => { promptToken = token; return answer.Task; });
        var running = bridge.RunAsync("peer", _input, async _ =>
        {
            Outbound(bridge, "query"); bridge.OnInbound(null, Prompt("peer", "query", "permission"));
            bridge.OnInbound(null, Closed(peer, parent, "permission", target, kind, version));
            Assert.False(promptToken.IsCancellationRequested); answer.SetResult(true); await Task.Yield(); return 0;
        }, default);
        await running;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Close_before_request_prevents_a_prompt_even_before_the_outbound_id_is_observed(bool early)
    {
        _input.PromptProtocolVersion = 1; using var bridge = Bridge();
        await bridge.RunAsync("peer", _input, _ =>
        {
            if (!early) Outbound(bridge, "query");
            bridge.OnInbound(null, Closed("peer", "query", "permission")); bridge.OnInbound(null, Prompt("peer", "query", "permission"));
            if (early) Outbound(bridge, "query"); return Task.FromResult(0);
        }, default);
        Assert.Equal(0, _shown); Assert.Empty(_permissions);
    }

    [Fact]
    public async Task Legacy_turns_ignore_close_events_and_keep_the_existing_response_path()
    {
        using var bridge = Bridge(); await bridge.RunAsync("peer", _input, _ =>
        {
            Outbound(bridge, "query"); bridge.OnInbound(null, Closed("peer", "query", "permission"));
            bridge.OnInbound(null, Prompt("peer", "query", "permission")); return Task.FromResult(0);
        }, default);
        Assert.True(Assert.Single(_permissions).Granted);
    }

    [Fact]
    public async Task Owner_closed_question_is_cancelled_and_cannot_send_a_late_answer()
    {
        _input.PromptProtocolVersion = 1; var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<QuestionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken promptToken = default;
        using var bridge = new CliRemoteInteractionBridge("local", (_, _) => Task.FromResult(false), (_, token) => { promptToken = token; shown.TrySetResult(); return answer.Task; },
            (_, _, _) => { }, (_, _, response) => _answers.Add(response));
        var finish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = bridge.RunAsync("peer", _input, _ =>
        {
            Outbound(bridge, "query"); bridge.OnInbound(null, ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "peer", new SessionEventBody
            { Stream = "question_request", Chunk = System.Text.Json.JsonSerializer.Serialize(new RemoteQuestionRequestBody { RequestId = "question", Request = new() { Question = "Which?" } }) }, "local", "query")); return finish.Task;
        }, default);
        await shown.Task; bridge.OnInbound(null, Closed("peer", "query", "question", kind: "question"));
        Assert.True(promptToken.IsCancellationRequested); answer.SetResult(new() { Answer = "late" }); finish.SetResult(0); await running; Assert.Empty(_answers);
    }

    [Fact]
    public async Task Unrelated_prompt_noise_cannot_evict_the_active_turns_duplicate_protection()
    {
        using var bridge = Bridge();
        await bridge.RunAsync("peer", _input, _ =>
        {
            Outbound(bridge, "query"); bridge.OnInbound(null, Prompt("peer", "query", "permission"));
            for (var i = 0; i < 1100; i++) bridge.OnInbound(null, Prompt("other", "unrelated", "noise-" + i));
            bridge.OnInbound(null, Prompt("peer", "query", "permission")); return Task.FromResult(0);
        }, default);
        Assert.Equal(1, _shown); Assert.Single(_permissions, reply => reply.Granted);
    }

    private CliRemoteInteractionBridge Bridge(Func<string, CancellationToken, Task<bool>>? permission = null)
        => new("local", permission ?? ((text, _) => { _shown++; Assert.Contains("Peer peer", text); return Task.FromResult(true); }),
            (request, _) =>
            {
                Assert.True(request.MultiSelect);
                Assert.Equal("Detail", Assert.Single(request.Options).Description);
                return Task.FromResult(new QuestionResponse { Answer = "One", SelectedOptions = ["One"] });
            }, (peer, id, granted) => _permissions.Add((peer, id, granted)), (_, _, response) => _answers.Add(response));

    private void Outbound(CliRemoteInteractionBridge bridge, string id) => bridge.OnOutbound(null,
        ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.SessionInput, "local", _input, "peer", envelopeId: id));

    private static ConnectionEnvelope Prompt(string peer, string parent, string id, string target = "local", string pattern = "build")
        => ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, peer,
            new SessionEventBody { Stream = "permission_request", Chunk = System.Text.Json.JsonSerializer.Serialize(
                new RemotePermissionRequestBody { RequestId = id, Request = new PermissionRequest { Permission = "bash", Patterns = [pattern] } }) },
            target, parent);

    private static ConnectionEnvelope Closed(string peer, string parent, string id, string target = "local", string kind = "permission", int version = 1) =>
        ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, peer, new SessionEventBody { Kind = "prompt_closed", Stream = "prompt_closed", Chunk = System.Text.Json.JsonSerializer.Serialize(new RemotePromptClosedBody { Version = version, RequestId = id, PromptKind = kind }) }, target, parent);
}
