using System.Collections.Concurrent;
using System.Text;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

/// <summary>
/// Owners before 5 Nov 2026 number every recorded SSE line, blank separators
/// included, and send each blank one as an empty chunk. A receiver that dropped
/// those stalled the raw lane at TextSeq 2 and failed long replies with
/// "Remote query stream reorder limit exceeded".
/// </summary>
[Collection("SearchHistoryUi")]
public sealed class RawBlankLineSequenceTests
{
    private static RemoteQueryResponseLimits Limits => new(3, 2, 1_000_000, 2_000_000, 4096, 4, 4096, 1_000_000);

    [Fact]
    public async Task Empty_numbered_raw_chunks_take_their_slot_so_a_long_reply_completes()
    {
        await using var wire = new Wire(Limits);
        var query = wire.Ask("owner");
        var request = wire.Input("owner");

        // Forty SSE events, each followed by its blank separator line: far more
        // than the four out-of-order chunks this receiver may buffer.
        var sequence = 0;
        for (var i = 0; i < 40; i++)
        {
            wire.Deliver(wire.Raw(request, ++sequence, "data: {\"choices\":[{\"delta\":{\"content\":\"w" + i + " \"}}]}"));
            wire.Deliver(wire.Raw(request, ++sequence, ""));
        }

        wire.Deliver(wire.Raw(request, ++sequence, "data: [DONE]"));
        wire.Reply(request, "done");

        var result = await query;
        Assert.Equal("done", result.Output);
        Assert.Empty(wire.Cancels);
    }

    [Fact]
    public async Task A_real_gap_in_the_raw_lane_is_still_refused()
    {
        await using var wire = new Wire(Limits);
        var query = wire.Ask("owner");
        var request = wire.Input("owner");

        // Seq 2 never comes, and it is not an empty chunk either: a genuine loss.
        wire.Deliver(wire.Raw(request, 1, "data: {\"choices\":[{\"delta\":{\"content\":\"a\"}}]}"));
        for (var sequence = 3; sequence <= 8; sequence++)
        {
            wire.Deliver(wire.Raw(request, sequence, "data: {\"choices\":[{\"delta\":{\"content\":\"b\"}}]}"));
        }

        var error = await Assert.ThrowsAsync<RemoteQueryResponseException>(() => query);
        Assert.Contains("reorder limit", error.Message);
        Assert.Single(wire.Cancels);
    }

    private sealed class Wire : IAsyncDisposable, IRemoteCommandHandler
    {
        private readonly CliHostedWork _host;
        private readonly RemoteSessionService _sessions;
        private readonly string _local;
        internal readonly ConcurrentQueue<ConnectionEnvelope> Inputs = new(), Cancels = new();

        internal Wire(RemoteQueryResponseLimits limits)
        {
            _host = new(default, queryResponseLimits: limits);
            var identity = new DeviceIdentityService();
            _local = identity.LoadOrCreate().DeviceId;
            _sessions = new(identity, this, null, null, null, _host);
            _sessions.OutboundMessageCreated += (_, text) =>
            {
                var envelope = ConnectionMessageSerializer.DeserializeEnvelope(text)!;
                if (envelope.Type == ConnectionMessageTypes.SessionInput)
                {
                    Inputs.Enqueue(envelope);
                }

                if (envelope.Type == ConnectionMessageTypes.SessionCancel)
                {
                    Cancels.Enqueue(envelope);
                }
            };
        }

        internal Task<RemoteCommandResult> Ask(string peer) =>
            _sessions.QueryStreamingAsync(peer, peer, new SessionInputBody { Kind = SessionInputBody.KindText, Text = "query" }, _ => { });

        internal ConnectionEnvelope Input(string peer) => Inputs.Last(item => item.TargetDeviceId == peer);

        /// <summary>A raw-lane frame shaped the way the owner sends it; an empty line becomes an empty chunk.</summary>
        internal ConnectionEnvelope Raw(ConnectionEnvelope request, int sequence, string line) =>
            ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, request.TargetDeviceId!,
                new SessionEventBody { Kind = "output", Stream = "raw", TextSeq = sequence, Chunk = Convert.ToBase64String(Encoding.UTF8.GetBytes(line)) },
                _local, request.Id);

        internal void Deliver(ConnectionEnvelope response) => _sessions.HandleInboundEnvelope(response);

        internal void Reply(ConnectionEnvelope request, string text) =>
            Deliver(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent, request.TargetDeviceId!,
                new SessionEventBody { Kind = "status", Chunk = text }, _local, request.Id));

        public string GetWelcomeText() => "";

        public Task<RemoteCommandResult> ExecuteAsync(string text, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No local execution");

        public async ValueTask DisposeAsync()
        {
            _sessions.NotifyTransportDisconnected(null, "fixture cleanup");
            await _host.DisposeAsync();
            _sessions.Dispose();
        }
    }
}
