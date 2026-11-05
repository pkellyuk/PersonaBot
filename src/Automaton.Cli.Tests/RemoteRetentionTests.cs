using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class RemoteRetentionTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static RemoteRetentionLimits Limits => new(4, 2, 20_000, 10_000, 8, 256, 2, 4, 64, 192, 256);
    private static ConnectionEnvelope State(string peer, int sequence) => ConnectionMessageSerializer.CreateEnvelope(
        ConnectionMessageTypes.TreeSnapshot, peer, new TreeSnapshotBody { Sequence = sequence });
    private static RemoteSessionService Service(IHostedWork? work, DeviceIdentityService? identity = null) =>
        new(identity ?? new(), new Commands(), null, null, null, work);

    [Fact]
    public async Task Active_state_application_counts_toward_peer_and_global_limits_without_reordering_accepted_updates()
    {
        await using var queue = new CliSocketSendQueue(); await using var host = new CliHostedWork(default, queue, retentionLimits: Limits);
        using var one = new QueueProbeSocket(); using var two = new QueueProbeSocket(); using var three = new QueueProbeSocket();
        queue.BindPeer("one", one); queue.BindPeer("two", two); queue.BindPeer("three", three);
        var entered = Signal(); var finished = Signal(); using var release = new ManualResetEventSlim(); var applied = new ConcurrentQueue<long>();
        using var sessions = Service(host);
        queue.Failed += (socket, reason) => sessions.NotifyTransportDisconnected(ReferenceEquals(socket, one) ? "one" : "three", reason);
        sessions.TreeSnapshotReceived += (_, update) =>
        {
            if (update.Sequence == 1) { entered.TrySetResult(); release.Wait(); }
            applied.Enqueue(update.Sequence); if (applied.Count == 4) finished.TrySetResult();
        };
        var pending = sessions.QueryAsync("one", "One", "status");
        try
        {
            sessions.HandleInboundEnvelope(State("one", 1)); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            sessions.HandleInboundEnvelope(State("one", 2)); sessions.HandleInboundEnvelope(State("one", 3));
            Assert.Equal(WebSocketState.Aborted, one.State); Assert.False((await pending.WaitAsync(TimeSpan.FromSeconds(3))).Success);
            sessions.HandleInboundEnvelope(State("two", 4)); sessions.HandleInboundEnvelope(State("three", 5));
            sessions.HandleInboundEnvelope(State("three", 6));
            Assert.Equal(WebSocketState.Aborted, three.State); Assert.Equal(WebSocketState.Open, two.State);
        }
        finally { release.Set(); }
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(3)); await host.DisposeAsync();
        Assert.Equal(new long[] { 1, 2, 4, 5 }, applied);
        Assert.Equal(2, sessions.GetInboundStateUpdateSnapshot().Count(item => item.Status.StartsWith("Rejected")));
    }

    [Fact]
    public async Task State_utf8_budgets_are_reclaimed_after_processing_and_include_queued_bodies()
    {
        using var document = JsonDocument.Parse("{\"sequence\":1,\"snapshot\":{},\"padding\":\"é😀\"}");
        var body = document.RootElement.Clone(); var bytes = Encoding.UTF8.GetByteCount(body.GetRawText());
        Assert.True(bytes > body.GetRawText().Length);
        var limits = Limits with { StateUpdates = 20, StateUpdatesPerPeer = 20, StateBytes = bytes * 2, StateBytesPerPeer = bytes };
        await using var queue = new CliSocketSendQueue(); await using var host = new CliHostedWork(default, queue, retentionLimits: limits);
        var work = new TracedWork(host) { Gate = Signal() }; using var sessions = Service(work);
        using var one = new QueueProbeSocket(); using var two = new QueueProbeSocket(); using var three = new QueueProbeSocket();
        queue.BindPeer("one", one); queue.BindPeer("two", two); queue.BindPeer("three", three);
        var applied = 0; sessions.TreeSnapshotReceived += (_, _) => Interlocked.Increment(ref applied);
        ConnectionEnvelope Update(string peer) { var result = State(peer, 1); result.Body = body; return result; }
        try
        {
            sessions.HandleInboundEnvelope(Update("one")); sessions.HandleInboundEnvelope(Update("one"));
            sessions.HandleInboundEnvelope(Update("two")); sessions.HandleInboundEnvelope(Update("three"));
            Assert.Equal(WebSocketState.Aborted, one.State); Assert.Equal(WebSocketState.Aborted, three.State);
            Assert.Equal(WebSocketState.Open, two.State); Assert.Equal(0, applied);
        }
        finally { work.Gate.TrySetResult(); }
        await work.Done.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Equal(2, applied);
        work.Done = Signal(); sessions.HandleInboundEnvelope(Update("two"));
        await work.Done.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Equal(3, applied); Assert.Equal(WebSocketState.Open, two.State);
    }

    [Fact]
    public async Task Refused_processor_start_discards_reserved_state_explicitly_and_releases_capacity_for_reconnect()
    {
        var limits = Limits with { StateUpdates = 1, StateUpdatesPerPeer = 1 };
        await using var queue = new CliSocketSendQueue(); await using var host = new CliHostedWork(default, queue, retentionLimits: limits);
        var work = new TracedWork(host) { RefuseProcessor = true }; using var sessions = Service(work);
        using var oldSocket = new QueueProbeSocket(); using var freshSocket = new QueueProbeSocket(); queue.BindPeer("one", oldSocket);
        sessions.HandleInboundEnvelope(State("one", 1));
        Assert.Equal(WebSocketState.Aborted, oldSocket.State);
        Assert.Contains(sessions.GetInboundStateUpdateSnapshot(), item => item.Status.StartsWith("Discarded"));
        work.RefuseProcessor = false; queue.BindPeer("one", freshSocket);
        sessions.HandleInboundEnvelope(State("one", 2)); await work.Done.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(WebSocketState.Open, freshSocket.State);
        Assert.Contains(sessions.GetInboundStateUpdateSnapshot(), item => item.Status == "Processed");
    }

    [Fact]
    public async Task Application_failure_fails_only_the_source_transport_and_does_not_strand_other_peers_updates()
    {
        await using var queue = new CliSocketSendQueue(); await using var host = new CliHostedWork(default, queue, retentionLimits: Limits);
        var work = new TracedWork(host) { Gate = Signal() }; using var sessions = Service(work);
        using var one = new QueueProbeSocket(); using var two = new QueueProbeSocket(); queue.BindPeer("one", one); queue.BindPeer("two", two);
        var failed = State("one", 1); var good = State("two", 2); good.Id = failed.Id;
        sessions.TreeSnapshotReceived += (_, update) => { if (update.SourceDeviceId == "one") throw new InvalidDataException("fixture apply fault"); };
        try { sessions.HandleInboundEnvelope(failed); sessions.HandleInboundEnvelope(good); }
        finally { work.Gate.TrySetResult(); }
        await work.Done.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(WebSocketState.Aborted, one.State); Assert.Equal(WebSocketState.Open, two.State);
        var history = sessions.GetInboundStateUpdateSnapshot();
        Assert.Equal("Failed", Assert.Single(history, item => item.SourceDeviceId == "one").Status);
        Assert.Equal("Processed", Assert.Single(history, item => item.SourceDeviceId == "two").Status);
    }

    [Fact]
    public async Task Diagnostic_previews_are_bounded_and_marked_without_truncating_the_transmitted_input()
    {
        await using var host = new CliHostedWork(default, retentionLimits: Limits); using var sessions = Service(host);
        var sent = new List<ConnectionEnvelope>(); sessions.OutboundMessageCreated += (_, text) => sent.Add(ConnectionMessageSerializer.DeserializeEnvelope(text)!);
        var full = new string('x', 2000);
        for (var i = 0; i < 20; i++) sessions.SendInput("one", full);
        Assert.Equal(20, sent.Count);
        Assert.All(sent, item => Assert.Equal(full, ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(item)!.Text));
        var history = sessions.GetInboundStateUpdateSnapshot(); Assert.Equal(Limits.DiagnosticEntries, history.Count);
        Assert.All(history, item =>
        {
            Assert.True(item.BodyJson.Length <= Limits.DiagnosticBodyCharacters);
            using var preview = JsonDocument.Parse(item.BodyJson); Assert.True(preview.RootElement.GetProperty("omitted").GetBoolean());
        });
        var snapshot = sessions.Sessions.Single(); snapshot.Messages.Clear();
        Assert.NotEmpty(sessions.GetSessionByRemoteDeviceId("one")!.Messages);
    }

    [Fact]
    public async Task Session_preview_limits_cover_global_characters_lru_eviction_names_and_surrogate_boundaries()
    {
        await using var host = new CliHostedWork(default, retentionLimits: Limits); using var sessions = Service(host);
        void Message(string peer, string text) => sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.SessionEvent, peer, new SessionEventBody { Kind = "data", Chunk = text }));
        for (var i = 0; i < 10; i++) { Message("one", new string('a', 60)); Message("two", new string('b', 60)); }
        var logs = sessions.Sessions; Assert.True(logs.Sum(item => item.Messages.Sum(message => message.Text.Length)) <= Limits.TotalSessionCharacters);
        Assert.All(logs, item => { Assert.True(item.DiagnosticHistoryTruncated); Assert.True(item.Messages.Count <= Limits.MessagesPerSession); });
        sessions.GetOrCreateSession("three", new string('n', 2000));
        Message("three", new string('x', 49) + "😀" + new string('z', 100));
        logs = sessions.Sessions; Assert.Equal(2, logs.Count); Assert.Null(sessions.GetSessionByRemoteDeviceId("one"));
        Assert.All(logs, item =>
        {
            Assert.True(item.RemoteDeviceName.Length <= 512);
            Assert.True(item.Messages.Sum(message => message.Text.Length) <= Limits.SessionCharacters);
            Assert.All(item.Messages, message => { Assert.True(message.Text.Length <= Limits.MessageCharacters); Assert.Equal(message.Text, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(message.Text))); });
        });
        Assert.True(logs.Sum(item => item.Messages.Sum(message => message.Text.Length)) <= Limits.TotalSessionCharacters);
    }

    [Fact]
    public async Task Pending_query_survives_diagnostic_log_eviction_and_returns_the_full_result()
    {
        await using var host = new CliHostedWork(default, retentionLimits: Limits with { Sessions = 1 });
        var identity = new DeviceIdentityService(); using var sessions = Service(host, identity); ConnectionEnvelope? sent = null;
        sessions.OutboundMessageCreated += (_, text) => sent = ConnectionMessageSerializer.DeserializeEnvelope(text);
        var query = sessions.QueryAsync("one", "One", "status", recordInSession: true); Assert.NotNull(sent);
        sessions.GetOrCreateSession("two", "Two"); Assert.Null(sessions.GetSessionByRemoteDeviceId("one"));
        var full = new string('r', 2000);
        sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "one",
            new SessionEventBody { Kind = "status", Chunk = full }, identity.LoadOrCreate().DeviceId, sent.Id));
        Assert.Equal(full, (await query.WaitAsync(TimeSpan.FromSeconds(3))).Output);
        Assert.True(sessions.GetSessionByRemoteDeviceId("one")!.DiagnosticHistoryTruncated);
    }

    [Fact]
    public void Legacy_host_keeps_complete_logs_and_diagnostic_bodies()
    {
        using var sessions = Service(null); var full = new string('x', 2000);
        for (var i = 0; i < 10; i++) sessions.SendInput("one", full);
        var log = sessions.GetSessionByRemoteDeviceId("one")!;
        Assert.Equal(10, log.Messages.Count); Assert.All(log.Messages, message => Assert.Equal(full, message.Text));
        Assert.False(log.DiagnosticHistoryTruncated);
        Assert.Contains(full, sessions.GetInboundStateUpdateSnapshot()[0].BodyJson);
    }

    [Fact]
    public async Task Failing_a_logical_peer_aborts_its_relay_writer_and_preserves_an_independent_direct_peer()
    {
        await using var queue = new CliSocketSendQueue(); var entered = Signal();
        using var relay = new QueueProbeSocket(async (_, _, token) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); });
        using var direct = new QueueProbeSocket(); queue.BindPeer("master", relay, relay: true); queue.BindPeer("direct", direct);
        var writing = queue.SendTextAsync(relay, "held", null, default); await entered.Task;
        var failures = 0; queue.Failed += (_, _) => Interlocked.Increment(ref failures);
        queue.FailPeer("logical-peer", "state overflow"); queue.FailPeer("logical-peer", "repeated failure");
        await Assert.ThrowsAsync<ConnectionTransportException>(() => writing);
        await queue.SendTextAsync(direct, "healthy", null, default); Assert.Equal(WebSocketState.Open, direct.State); Assert.Equal(1, failures);
    }

    [Fact]
    public async Task A_queued_old_connection_failure_cannot_abort_its_replacement_or_fail_a_new_query()
    {
        await using var queue = new CliSocketSendQueue(); await using var host = new CliHostedWork(default, queue, retentionLimits: Limits);
        var work = new TracedWork(host) { Gate = Signal() }; var identity = new DeviceIdentityService(); using var sessions = Service(work, identity);
        using var old = new QueueProbeSocket(); using var replacement = new QueueProbeSocket(); queue.BindPeer("one", old);
        sessions.TreeSnapshotReceived += (_, update) => { if (update.Sequence == 1) throw new InvalidDataException("old epoch fault"); };
        ConnectionEnvelope? request = null; sessions.OutboundMessageCreated += (_, text) => request = ConnectionMessageSerializer.DeserializeEnvelope(text);
        var failures = 0; queue.Failed += (_, _) => Interlocked.Increment(ref failures);
        sessions.HandleInboundEnvelope(State("one", 1));
        queue.BindPeer("one", replacement);
        var query = sessions.QueryAsync("one", "One", "new connection query"); Assert.NotNull(request);
        try { sessions.HandleInboundEnvelope(State("one", 2)); }
        finally { work.Gate.TrySetResult(); }
        await work.Done.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(WebSocketState.Open, replacement.State); Assert.Equal(0, failures); Assert.False(query.IsCompleted);
        sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, "one",
            new SessionEventBody { Kind = "status", Chunk = "fresh" }, identity.LoadOrCreate().DeviceId, request.Id));
        Assert.Equal("fresh", (await query.WaitAsync(TimeSpan.FromSeconds(3))).Output);
    }

    [Fact]
    public async Task Duplicate_update_ids_cannot_turn_an_overflow_diagnostic_into_a_success()
    {
        await using var host = new CliHostedWork(default, retentionLimits: Limits with { StateUpdates = 1, StateUpdatesPerPeer = 1 });
        var work = new TracedWork(host) { Gate = Signal() }; using var sessions = Service(work);
        var first = State("one", 1); var duplicate = State("one", 2); duplicate.Id = first.Id;
        try { sessions.HandleInboundEnvelope(first); sessions.HandleInboundEnvelope(duplicate); }
        finally { work.Gate.TrySetResult(); }
        await work.Done.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var history = sessions.GetInboundStateUpdateSnapshot();
        Assert.Single(history, item => item.Status == "Processed");
        Assert.Single(history, item => item.Status.StartsWith("Rejected"));
    }

    private sealed class TracedWork(CliHostedWork owner) : IHostedWork
    {
        internal TaskCompletionSource? Gate;
        internal TaskCompletionSource Done = Signal();
        internal bool RefuseProcessor;
        public RemoteRetentionLimits RemoteRetention => owner.RemoteRetention;
        public void FailRemotePeer(string peer, string reason) => owner.FailRemotePeer(peer, reason);
        public Action<string>? CaptureRemotePeerFailure(string peer) => owner.CaptureRemotePeerFailure(peer);
        public bool TryRun(string name, Func<CancellationToken, Task> operation)
        {
            if (name != "remote state updates") return owner.TryRun(name, operation);
            if (RefuseProcessor) return false;
            var done = Done;
            return owner.TryRun(name, async token => { if (Gate != null) await Gate.Task; try { await operation(token); } finally { done.TrySetResult(); } });
        }
    }
    private sealed class Commands : IRemoteCommandHandler
    {
        public string GetWelcomeText() => "";
        public Task<RemoteCommandResult> ExecuteAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(new RemoteCommandResult { Success = true, Output = "done" });
    }
}
