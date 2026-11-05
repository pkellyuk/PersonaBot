using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class RemoteAdmissionTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ConnectionEnvelope Input(string peer, string text = "wait") => ConnectionMessageSerializer.CreateEnvelope(
        ConnectionMessageTypes.SessionInput, peer, new SessionInputBody { Kind = "text", Text = text });
    private static CliRemoteRequestLimits Limits(int total = 2, int peer = 1) => new(total, peer, 100_000, 100_000);

    [Fact]
    public async Task Count_admission_preserves_controls_and_holds_slots_until_cancelled_cleanup_finishes()
    {
        await using var host = new CliHostedWork(default, requestLimits: Limits());
        var release = Signal(); var cancelled = Signal(); var first = Input("one"); var second = Input("two"); second.Id = first.Id;
        var calls = 0;
        async Task Hold(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cancelled.TrySetResult(); await release.Task; }
        }
        try
        {
            Assert.Equal(RemoteRequestAdmission.Accepted, host.TryRunRemoteRequest("first", first, Hold));
            Assert.Equal(RemoteRequestAdmission.Duplicate, host.TryRunRemoteRequest("duplicate", first, _ => throw new Exception("Duplicate ran")));
            Assert.Equal(RemoteRequestAdmission.Refused, host.TryRunRemoteRequest("peer overflow", Input("one"), Hold));
            Assert.Equal(RemoteRequestAdmission.Accepted, host.TryRunRemoteRequest("second", second, Hold));
            Assert.Equal(RemoteRequestAdmission.Refused, host.TryRunRemoteRequest("global overflow", Input("three"), Hold));
            Assert.True(host.TryRun("reply lane", _ => Task.CompletedTask));
            Assert.False(host.CancelRemoteRequest("forged", first.Id));
            Assert.True(host.CancelRemoteRequest("one", first.Id)); await cancelled.Task;
            Assert.Equal(RemoteRequestAdmission.Refused, host.TryRunRemoteRequest("cleanup still owns slot", Input("three"), Hold));
            Assert.Equal(2, calls);
            release.TrySetResult(); host.CancelRemoteRequests(null);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Serialized_utf8_bytes_enforce_peer_and_global_budgets_and_are_released()
    {
        using var document = JsonDocument.Parse("{\"data\":\"é😀\"}");
        var body = document.RootElement.Clone(); var bytes = Encoding.UTF8.GetByteCount(body.GetRawText());
        Assert.True(bytes > body.GetRawText().Length);
        await using var host = new CliHostedWork(default, requestLimits: new(10, 10, bytes * 2, bytes));
        var release = Signal();
        ConnectionEnvelope Request(string peer) { var result = Input(peer); result.Body = body; return result; }
        try
        {
            Assert.Equal(RemoteRequestAdmission.Accepted, host.TryRunRemoteRequest("one", Request("one"), _ => release.Task));
            Assert.Equal(RemoteRequestAdmission.Refused, host.TryRunRemoteRequest("peer bytes", Request("one"), _ => throw new Exception("Overflow ran")));
            Assert.Equal(RemoteRequestAdmission.Accepted, host.TryRunRemoteRequest("two", Request("two"), _ => release.Task));
            Assert.Equal(RemoteRequestAdmission.Refused, host.TryRunRemoteRequest("global bytes", Request("three"), _ => throw new Exception("Overflow ran")));
        }
        finally { release.TrySetResult(); }
        var next = Request("three"); RemoteRequestAdmission admitted = RemoteRequestAdmission.Refused;
        for (var i = 0; i < 100 && admitted != RemoteRequestAdmission.Accepted; i++)
        { admitted = host.TryRunRemoteRequest("reclaimed", next, _ => Task.CompletedTask); if (admitted != RemoteRequestAdmission.Accepted) await Task.Delay(10); }
        Assert.Equal(RemoteRequestAdmission.Accepted, admitted);
    }

    [Fact]
    public async Task Refused_requests_receive_correlated_errors_while_replies_and_cancellation_still_flow()
    {
        await using var host = new CliHostedWork(default, requestLimits: Limits(1));
        var entered = Signal(); var cancelled = Signal(); var calls = 0;
        var identity = new DeviceIdentityService(); var local = identity.LoadOrCreate().DeviceId;
        using var sessions = new RemoteSessionService(identity, new Commands(async (_, token) =>
        { Interlocked.Increment(ref calls); entered.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { cancelled.TrySetResult(); } }), remoteConversationService: null, deviceTopologyService: null, inboxService: null, workHost: host);
        var sent = new ConcurrentQueue<ConnectionEnvelope>(); sessions.OutboundMessageCreated += (_, text) => sent.Enqueue(ConnectionMessageSerializer.DeserializeEnvelope(text)!);
        var first = Input("one"); sessions.HandleInboundEnvelope(first); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        sessions.HandleInboundEnvelope(first); Assert.Equal(1, calls);
        var refused = Input("two"); sessions.HandleInboundEnvelope(refused);
        var error = Assert.Single(sent.Where(item => item.ReplyTo == refused.Id));
        Assert.Equal("two", error.TargetDeviceId); Assert.Equal("error", ConnectionMessageSerializer.DeserializeBody<SessionEventBody>(error)!.Kind);
        Assert.Contains("not started", ConnectionMessageSerializer.DeserializeBody<SessionEventBody>(error)!.Chunk);

        var query = sessions.QueryAsync("other", "Other", "status");
        var outbound = Assert.Single(sent.Where(item => item.Type == ConnectionMessageTypes.SessionInput && item.TargetDeviceId == "other"));
        sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "other", new SessionEventBody { Kind = "status", Chunk = "ready" }, local, outbound.Id));
        Assert.True((await query.WaitAsync(TimeSpan.FromSeconds(3))).Success);
        sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionCancel, "one", new SessionCancelBody { RequestId = first.Id }, local));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Tool_and_repeated_page_refusals_use_their_own_response_protocol_without_leaking_page_slots()
    {
        await using var host = new CliHostedWork(default, requestLimits: Limits(1));
        var first = Input("one"); var release = Signal();
        Assert.Equal(RemoteRequestAdmission.Accepted, host.TryRunRemoteRequest("occupied", first, _ => release.Task));
        var identity = new DeviceIdentityService(); var local = identity.LoadOrCreate().DeviceId;
        using var sessions = new RemoteSessionService(identity, new Commands(), remoteConversationService: null, deviceTopologyService: null, inboxService: null, workHost: host);
        var sent = new List<ConnectionEnvelope>(); sessions.OutboundMessageCreated += (_, text) => sent.Add(ConnectionMessageSerializer.DeserializeEnvelope(text)!);
        try
        {
            var tool = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.ToolInvoke, "two", new ToolInvokeBody { ToolId = "must-not-run" }, local);
            sessions.HandleInboundEnvelope(tool);
            Assert.Contains("not started", ConnectionMessageSerializer.DeserializeBody<ToolInvokeResponseBody>(Assert.Single(sent))!.Error);
            Assert.Equal(tool.Id, sent[0].ReplyTo); Assert.Equal(ConnectionMessageTypes.ToolInvokeResponse, sent[0].Type);
            for (var i = 0; i < 12; i++)
            {
                var page = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.RememberSearch, "two", new { page = new { version = 1 } }, local);
                sessions.HandleInboundEnvelope(page);
                var reply = Assert.Single(sent.Where(item => item.ReplyTo == page.Id));
                Assert.Equal(ConnectionMessageTypes.RememberSearchResponse, reply.Type);
                Assert.Contains("cannot admit", ConnectionMessageSerializer.DeserializeBody<RememberSearchResponseBody>(reply)!.Error);
            }
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_request_id_from_two_peers_has_independent_execution_and_cancellation(bool hosted)
    {
        await using var host = new CliHostedWork(default, requestLimits: Limits());
        var enteredOne = Signal(); var enteredTwo = Signal(); var cancelledOne = Signal(); var cancelledTwo = Signal();
        var identity = new DeviceIdentityService(); var local = identity.LoadOrCreate().DeviceId;
        using var sessions = new RemoteSessionService(identity, new Commands(async (text, token) =>
        {
            (text == "one" ? enteredOne : enteredTwo).TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { (text == "one" ? cancelledOne : cancelledTwo).TrySetResult(); }
        }), remoteConversationService: null, deviceTopologyService: null, inboxService: null, workHost: hosted ? host : null);
        var one = Input("peer-one", "one"); var two = Input("peer-two", "two"); two.Id = one.Id;
        sessions.HandleInboundEnvelope(one); sessions.HandleInboundEnvelope(two);
        await Task.WhenAll(enteredOne.Task, enteredTwo.Task).WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionCancel, "peer-one", new SessionCancelBody { RequestId = one.Id }, local));
            await cancelledOne.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(cancelledTwo.Task.IsCompleted);
            sessions.NotifyTransportDisconnected("peer-two", "fixture disconnect");
            await cancelledTwo.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { sessions.NotifyTransportDisconnected(null, "fixture cleanup"); }
    }

    [Fact]
    public async Task Cancellation_before_delegate_body_starts_is_not_lost_and_wrong_target_cannot_cancel_it()
    {
        await using var host = new CliHostedWork(default, requestLimits: Limits(1)); var release = Signal(); var cancelled = Signal(); var ran = false;
        var identity = new DeviceIdentityService(); var local = identity.LoadOrCreate().DeviceId;
        using var sessions = new RemoteSessionService(identity, new Commands(), remoteConversationService: null, deviceTopologyService: null, inboxService: null, workHost: host);
        var input = Input("one");
        Assert.Equal(RemoteRequestAdmission.Accepted, host.TryRunRemoteRequest("delayed dispatch", input, async token =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            await release.Task; token.ThrowIfCancellationRequested(); ran = true;
        }));
        try
        {
            sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionCancel, "one", new SessionCancelBody { RequestId = input.Id }, "wrong-host"));
            Assert.False(cancelled.Task.IsCompleted);
            sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionCancel, "one", new SessionCancelBody { RequestId = input.Id }, local));
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(ran);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Linked_cancellation_cleanup_keeps_its_admission_slot_without_holding_the_host_lock()
    {
        using var stop = new CancellationTokenSource();
        await using var host = new CliHostedWork(stop.Token, requestLimits: Limits(1));
        using var callbackRelease = new ManualResetEventSlim();
        var callbackEntered = Signal(); var bodyRelease = Signal(); var bodyLeft = Signal();
        var first = Input("one");
        Assert.Equal(RemoteRequestAdmission.Accepted, host.TryRunRemoteRequest("linked cleanup", first, async token =>
        {
            token.Register(() => { callbackEntered.TrySetResult(); callbackRelease.Wait(); });
            await bodyRelease.Task; bodyLeft.TrySetResult();
        }));
        var cancelling = Task.Run(() => stop.Cancel());
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)); bodyRelease.TrySetResult();
            await bodyLeft.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // Calls remain responsive while linked registration disposal waits
            // for the in-flight parent cancellation callback to return.
            var probes = Task.Run(async () =>
            {
                for (var i = 0; i < 10; i++)
                {
                    Assert.Equal(RemoteRequestAdmission.Refused, host.TryRunRemoteRequest("no premature release", Input("two"), _ => Task.CompletedTask));
                    Assert.True(host.CancelRemoteRequest("one", first.Id));
                    await Task.Delay(5);
                }
            });
            await probes.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { callbackRelease.Set(); bodyRelease.TrySetResult(); }
        await cancelling.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private sealed class Commands(Func<string, CancellationToken, Task>? run = null) : IRemoteCommandHandler
    {
        public string GetWelcomeText() => "";
        public async Task<RemoteCommandResult> ExecuteAsync(string text, CancellationToken cancellationToken = default)
        { if (run != null) await run(text, cancellationToken); return new() { Success = true, Output = "done" }; }
    }
}
