using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Automaton.AI.Services;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class PeerQueryResponseTests
{
    private static RemoteQueryResponseLimits Limits => new(3, 2, 5000, 10000, 16, 2, 10, 256);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Admission_is_global_and_peer_bound_and_cancellation_releases_it_even_when_cancel_delivery_fails()
    {
        await using var wire = new Wire(Limits with { Queries = 2, QueriesPerPeer = 1 }); using var stop = new CancellationTokenSource();
        var one = wire.Ask("one", stop.Token); var two = wire.Ask("two");
        await Assert.ThrowsAsync<RemoteQueryResponseException>(() => wire.Ask("one"));
        await Assert.ThrowsAsync<RemoteQueryResponseException>(() => wire.Ask("three")); Assert.Equal(2, wire.Inputs.Count);
        wire.ThrowCancel = true; stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => one);
        var three = wire.Ask("three"); Assert.Equal(3, wire.Inputs.Count);
        wire.Reply(wire.Input("two"), "two"); wire.Reply(wire.Input("three"), "three");
        Assert.Equal("two", (await two).Output); Assert.Equal("three", (await three).Output);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Single_reply_limits_count_utf8_body_bytes_and_preserve_exact_boundary(int allowance)
    {
        using var document = JsonDocument.Parse("{\"kind\":\"status\",\"stream\":\"session\",\"chunk\":\"é😀\"}");
        var body = document.RootElement.Clone(); var bytes = Encoding.UTF8.GetByteCount(body.GetRawText());
        Assert.True(bytes > body.GetRawText().Length);
        await using var wire = new Wire(Limits with { BytesPerQuery = bytes + allowance });
        var query = wire.Ask("one"); var response = wire.Frame(wire.Input("one"), new()); response.Body = body; wire.Deliver(response);
        if (allowance == 0) Assert.Equal("é😀", (await query).Output);
        else
        {
            var error = await Assert.ThrowsAsync<RemoteQueryResponseException>(() => query);
            Assert.False(TransientErrorPolicy.IsTransientException(error)); Assert.Single(wire.Cancels);
        }
    }

    [Fact]
    public async Task Shared_byte_limit_fails_the_offending_query_and_reclaims_cancelled_responses()
    {
        await using var sizing = new Wire(Limits); var sizeInput = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionInput, "local", new { }, "one");
        var bodyBytes = Encoding.UTF8.GetByteCount(sizing.Chunk(sizeInput, 1, "data").Body.GetRawText());
        await using var wire = new Wire(Limits with { TotalBytes = bodyBytes * 2, BytesPerQuery = bodyBytes * 5 }); using var stop = new CancellationTokenSource();
        var one = wire.Ask("one", stop.Token); var two = wire.Ask("two"); var three = wire.Ask("three");
        wire.Deliver(wire.Chunk(wire.Input("one"), 1, "data")); wire.Deliver(wire.Chunk(wire.Input("two"), 1, "data"));
        wire.Deliver(wire.Chunk(wire.Input("three"), 1, "data"));
        await Assert.ThrowsAsync<RemoteQueryResponseException>(() => three); Assert.False(two.IsCompleted);
        stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => one);
        wire.Reply(wire.Input("two"), "ok"); Assert.Equal("ok", (await two).Output);
    }

    [Fact]
    public async Task Duplicate_events_consume_the_event_allowance_and_cannot_keep_a_query_alive_forever()
    {
        await using var wire = new Wire(Limits with { EventsPerQuery = 2 }); var query = wire.Ask("one"); var request = wire.Input("one");
        var repeated = wire.Chunk(request, 1, "once"); wire.Deliver(repeated); wire.Deliver(repeated); wire.Reply(request, "must not succeed");
        await Assert.ThrowsAsync<RemoteQueryResponseException>(() => query); Assert.Equal(new[] { "once" }, wire.Text);
        Assert.Equal(request.Id, Assert.Single(wire.Cancels).ReplyTo); Assert.Single(wire.Inputs);
    }

    [Theory]
    [InlineData("text", false)]
    [InlineData("raw", false)]
    [InlineData("text", true)]
    [InlineData("raw", true)]
    public async Task Both_stream_lanes_have_bounded_reordering_and_sequence_distance(string lane, bool distant)
    {
        await using var wire = new Wire(Limits); var query = wire.Ask("one"); var request = wire.Input("one");
        if (distant) wire.Deliver(wire.Chunk(request, int.MaxValue, ": line", lane));
        else foreach (var sequence in new[] { 3, 2, 4 }) wire.Deliver(wire.Chunk(request, sequence, ": line", lane));
        await Assert.ThrowsAsync<RemoteQueryResponseException>(() => query); Assert.Empty(wire.Text); Assert.Single(wire.Cancels);
    }

    [Fact]
    public async Task Reordering_within_the_window_delivers_in_order_and_keeps_the_complete_final_payload()
    {
        await using var wire = new Wire(Limits); var query = wire.Ask("one"); var request = wire.Input("one");
        foreach (var sequence in new[] { 3, 1, 2 }) wire.Deliver(wire.Chunk(request, sequence, sequence.ToString()));
        var final = new string('f', 1000); wire.Reply(request, final);
        Assert.Equal(new[] { "1", "2", "3" }, wire.Text); Assert.Equal(final, (await query).Output); Assert.Empty(wire.Cancels);
    }

    [Theory]
    [InlineData("text", "😀x", "y")]
    [InlineData("raw", ":😀", ":a")]
    public async Task Decoded_character_allowance_counts_utf16_before_delivery_or_replay(string lane, string first, string second)
    {
        await using var wire = new Wire(Limits with { DecodedCharacters = 3 }); var query = wire.Ask("one"); var request = wire.Input("one");
        wire.Deliver(wire.Chunk(request, 1, first, lane)); wire.Deliver(wire.Chunk(request, 2, second, lane));
        await Assert.ThrowsAsync<RemoteQueryResponseException>(() => query);
        if (lane == "text") Assert.Equal(new[] { first }, wire.Text); else Assert.Empty(wire.Text);
    }

    [Theory]
    [InlineData("not-base64")]
    [InlineData("/w==")]
    public async Task Invalid_base64_and_utf8_fail_explicitly_and_late_results_cannot_complete_a_new_query(string encoded)
    {
        await using var wire = new Wire(Limits with { Queries = 1 }); var failed = wire.Ask("one"); var old = wire.Input("one");
        wire.Deliver(wire.Frame(old, new() { Kind = "output", Stream = "text", TextSeq = 1, Chunk = encoded }));
        await Assert.ThrowsAsync<RemoteQueryResponseException>(() => failed);
        var fresh = wire.Ask("one"); var current = wire.Inputs.Last(); wire.Reply(old, "late"); Assert.False(fresh.IsCompleted);
        wire.Reply(current, "fresh"); Assert.Equal("fresh", (await fresh).Output);
    }

    [Fact]
    public async Task Wrong_peer_and_target_are_ignored_before_charging_the_owning_query()
    {
        await using var wire = new Wire(Limits with { BytesPerQuery = 256, EventsPerQuery = 1 }); var query = wire.Ask("one"); var request = wire.Input("one");
        var forged = wire.Frame(request, new() { Kind = "status", Chunk = new string('x', 2000) }); forged.SourceDeviceId = "other"; wire.Deliver(forged);
        var misrouted = wire.Frame(request, new() { Kind = "status", Chunk = new string('x', 2000) }); misrouted.TargetDeviceId = "other-local"; wire.Deliver(misrouted);
        Assert.False(query.IsCompleted); wire.Reply(request, "owner"); Assert.Equal("owner", (await query).Output); Assert.Empty(wire.Cancels);
    }

    [Fact]
    public async Task Authenticated_relay_can_report_routing_failure_but_cannot_supply_success_or_keep_trust_after_disconnect()
    {
        await using var wire = new Wire(Limits); wire.Sessions.NotifyRelayConnected("master");
        var query = wire.Ask("missing"); var request = wire.Input("missing");
        var forged = wire.Frame(request, new() { Kind = "status", Chunk = "forged success" }); forged.SourceDeviceId = "master"; wire.Deliver(forged);
        Assert.False(query.IsCompleted);
        var failure = wire.Frame(request, new() { Kind = "error", Stream = "session", Chunk = "The requested peer is not connected." }); failure.SourceDeviceId = "master"; wire.Deliver(failure);
        var result = await query; Assert.False(result.Success); Assert.Contains("not connected", result.Output);
        wire.Sessions.NotifyTransportDisconnected(null, "relay stopped");
        var fresh = wire.Ask("other"); var current = wire.Input("other");
        var stale = wire.Frame(current, new() { Kind = "error", Chunk = "old relay" }); stale.SourceDeviceId = "master"; wire.Deliver(stale);
        Assert.False(fresh.IsCompleted); wire.Reply(current, "owner"); Assert.Equal("owner", (await fresh).Output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ended_query_keeps_admission_until_its_inflight_callback_has_returned(bool cancelled)
    {
        await using var wire = new Wire(Limits with { Queries = 1 }); using var stop = new CancellationTokenSource(); using var release = new ManualResetEventSlim(); var entered = Signal();
        var query = wire.Ask("one", stop.Token, _ => { entered.TrySetResult(); release.Wait(); });
        var receive = Task.Run(() => wire.Deliver(wire.Chunk(wire.Input("one"), 1, "held")));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (cancelled) { stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query); }
            else { wire.Reply(wire.Input("one"), "complete"); Assert.Equal("complete", (await query).Output); }
            await Assert.ThrowsAsync<RemoteQueryResponseException>(() => wire.Ask("two")); Assert.Single(wire.Inputs);
        }
        finally { release.Set(); }
        await receive.WaitAsync(TimeSpan.FromSeconds(3)); var fresh = wire.Ask("two"); wire.Reply(wire.Input("two"), "done"); Assert.Equal("done", (await fresh).Output);
    }

    [Fact]
    public async Task Send_failure_releases_admission_and_is_not_classified_for_automatic_retry()
    {
        await using var wire = new Wire(Limits with { Queries = 1 }); wire.ThrowInput = true;
        var error = await Assert.ThrowsAsync<RemoteQueryResponseException>(() => wire.Ask("one")); Assert.False(TransientErrorPolicy.IsTransientException(error)); Assert.Single(wire.Inputs);
        wire.ThrowInput = false; var fresh = wire.Ask("one"); wire.Reply(wire.Inputs.Last(), "done"); Assert.Equal("done", (await fresh).Output);
    }

    [Fact]
    public async Task Malformed_terminal_body_fails_the_waiter_and_releases_admission()
    {
        await using var wire = new Wire(Limits with { Queries = 1 }); var failed = wire.Ask("one");
        var invalid = wire.Frame(wire.Input("one"), new());
        using var document = JsonDocument.Parse("{\"kind\":\"status\",\"seq\":\"invalid\"}"); invalid.Body = document.RootElement.Clone(); wire.Deliver(invalid);
        await Assert.ThrowsAsync<RemoteQueryResponseException>(() => failed);
        var fresh = wire.Ask("one"); wire.Reply(wire.Inputs.Last(), "done"); Assert.Equal("done", (await fresh).Output);
    }

    private sealed class Wire : IAsyncDisposable, IRemoteCommandHandler
    {
        private readonly CliHostedWork _host;
        internal readonly RemoteSessionService Sessions;
        private readonly string _local;
        internal readonly ConcurrentQueue<ConnectionEnvelope> Inputs = new(), Cancels = new();
        internal readonly ConcurrentQueue<string> Text = new();
        internal bool ThrowInput, ThrowCancel;
        internal Wire(RemoteQueryResponseLimits limits)
        {
            _host = new(default, queryResponseLimits: limits); var identity = new DeviceIdentityService(); _local = identity.LoadOrCreate().DeviceId;
            Sessions = new(identity, this, null, null, null, _host);
            Sessions.OutboundMessageCreated += (_, text) =>
            {
                var envelope = ConnectionMessageSerializer.DeserializeEnvelope(text)!;
                if (envelope.Type == ConnectionMessageTypes.SessionInput) { Inputs.Enqueue(envelope); if (ThrowInput) throw new IOException("fixture send failed"); }
                if (envelope.Type == ConnectionMessageTypes.SessionCancel) { Cancels.Enqueue(envelope); if (ThrowCancel) throw new IOException("fixture cancel failed"); }
            };
        }
        internal Task<RemoteCommandResult> Ask(string peer, CancellationToken token = default, Action<string>? chunk = null) =>
            Sessions.QueryStreamingAsync(peer, peer, new SessionInputBody { Kind = SessionInputBody.KindText, Text = "query" }, chunk ?? Text.Enqueue, cancellationToken: token);
        internal ConnectionEnvelope Input(string peer) => Inputs.Last(item => item.TargetDeviceId == peer);
        internal ConnectionEnvelope Frame(ConnectionEnvelope request, SessionEventBody body) =>
            ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, request.TargetDeviceId!, body, _local, request.Id);
        internal ConnectionEnvelope Chunk(ConnectionEnvelope request, int sequence, string text, string lane = "text") =>
            Frame(request, new() { Kind = "output", Stream = lane, TextSeq = sequence, Chunk = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) });
        internal void Deliver(ConnectionEnvelope response) => Sessions.HandleInboundEnvelope(response);
        internal void Reply(ConnectionEnvelope request, string text) => Deliver(Frame(request, new() { Kind = "status", Chunk = text }));
        public string GetWelcomeText() => "";
        public Task<RemoteCommandResult> ExecuteAsync(string text, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No local execution");
        public async ValueTask DisposeAsync() { Sessions.NotifyTransportDisconnected(null, "fixture cleanup"); await _host.DisposeAsync(); Sessions.Dispose(); }
    }
}
