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
public sealed class PeerRpcReplyTests
{
    private static RemoteQueryResponseLimits Limits => new(4, 2, 4096, 8192, 32, 4, 16, 2048);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task All_protocols_share_admission_and_disconnect_reclaims_every_kind()
    {
        await using var wire = new Wire(Limits with { Queries = 3 });
        var session = wire.Start("session", "one"); var tool = wire.Start("tool", "two"); var search = wire.Start("search", "three");
        await Assert.ThrowsAsync<RemoteQueryResponseException>(() => wire.Start("get", "four")); Assert.Equal(3, wire.Inputs.Count);
        wire.Sessions.NotifyTransportDisconnected(null, "fixture disconnect");
        Assert.NotNull(Error(await session)); Assert.NotNull(Error(await tool)); await Assert.ThrowsAsync<IOException>(() => search);
        var fresh = wire.Start("page-get", "four"); wire.Success(wire.Inputs.Last(), "fresh"); Assert.Null(Error(await fresh));
    }

    [Fact]
    public async Task Per_peer_admission_is_shared_by_tools_and_memory_without_blocking_other_peers()
    {
        await using var wire = new Wire(Limits);
        var tool = wire.Start("tool", "one"); var history = wire.Start("get", "one");
        await Assert.ThrowsAsync<RemoteQueryResponseException>(() => wire.Start("search", "one"));
        var other = wire.Start("search", "two"); Assert.Equal(3, wire.Inputs.Count);
        foreach (var input in wire.Inputs.ToArray()) wire.Success(input, "complete");
        Assert.Null(Error(await tool)); Assert.Null(Error(await history)); Assert.Null(Error(await other));
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("search")]
    [InlineData("get")]
    [InlineData("page-search")]
    [InlineData("page-get")]
    public async Task Real_master_router_returns_a_typed_missing_peer_failure_without_local_execution(string kind)
    {
        await using var wire = new Wire(Limits) { RouteMissing = true };
        var result = await wire.Start(kind, "missing").WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("not connected", Error(result)); Assert.Single(wire.Inputs); Assert.Equal(0, wire.LocalCalls);
        Assert.Equal(ReplyType(wire.Inputs.Single().Type), Assert.Single(wire.Routed).Type);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("tool")]
    [InlineData("search")]
    [InlineData("get")]
    [InlineData("page-search")]
    [InlineData("page-get")]
    public async Task Legacy_generic_transport_errors_from_the_authenticated_relay_complete_the_right_waiter(string kind)
    {
        await using var wire = new Wire(Limits); wire.Sessions.NotifyRelayConnected("master");
        var result = wire.Start(kind, "one"); var input = wire.Inputs.Single();
        wire.Deliver(wire.Frame(input, new ErrorBody { Message = "legacy unavailable target" }, "intruder", ConnectionMessageTypes.Error));
        Assert.False(result.IsCompleted);
        wire.Deliver(wire.Frame(input, new ErrorBody { Message = "legacy unavailable target" }, "master", ConnectionMessageTypes.Error));
        Assert.Contains("legacy unavailable", Error(await result.WaitAsync(TimeSpan.FromSeconds(3)))); Assert.Single(wire.Inputs);
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("search")]
    [InlineData("get")]
    public async Task Other_peers_and_router_payloads_cannot_forge_owner_results(string kind)
    {
        await using var wire = new Wire(Limits); wire.Sessions.NotifyRelayConnected("master");
        var result = wire.Start(kind, "one"); var input = wire.Inputs.Single();
        wire.Deliver(wire.Frame(input, FailureBody(input.Type, "forged"), "intruder")); Assert.False(result.IsCompleted);
        var forged = SuccessBody(input.Type, "forged"); SetError(forged, "master error with owner data");
        wire.Deliver(wire.Frame(input, forged, "master")); Assert.False(result.IsCompleted);
        var wrongTarget = wire.Frame(input, SuccessBody(input.Type, "wrong target")); wrongTarget.TargetDeviceId = "other-local";
        wire.Deliver(wrongTarget); Assert.False(result.IsCompleted);
        wire.Success(input, "owner"); Assert.Null(Error(await result));
    }

    [Fact]
    public async Task Router_failure_metadata_is_sanitized_instead_of_becoming_owner_history()
    {
        await using var wire = new Wire(Limits); wire.Sessions.NotifyRelayConnected("master");
        var task = wire.Start("get", "one"); var input = wire.Inputs.Single();
        wire.Deliver(wire.Frame(input, new RememberGetResponseBody { Error = "unavailable", ConversationId = "forged-id", SessionId = "forged-session", TotalMessages = 123 }, "master"));
        var result = Assert.IsType<RememberGetResponseBody>(await task);
        Assert.Equal("unavailable", result.Error); Assert.Empty(result.ConversationId); Assert.Empty(result.SessionId); Assert.Equal(0, result.TotalMessages);
    }

    [Theory]
    [InlineData("page-search")]
    [InlineData("page-get")]
    public async Task Versioned_pages_require_the_exact_peer_and_local_target(string kind)
    {
        await using var wire = new Wire(Limits); var task = wire.Start(kind, "one"); var input = wire.Inputs.Single();
        var untargeted = wire.Frame(input, FailureBody(input.Type, "wrong target")); untargeted.TargetDeviceId = null;
        wire.Deliver(untargeted); Assert.False(task.IsCompleted);
        wire.Deliver(wire.Frame(input, FailureBody(input.Type, "wrong peer"), "other")); Assert.False(task.IsCompleted);
        wire.Success(input, "owner"); Assert.Null(Error(await task));
    }

    [Theory]
    [InlineData("tool", 0)]
    [InlineData("search", 0)]
    [InlineData("get", 0)]
    [InlineData("tool", -1)]
    [InlineData("search", -1)]
    [InlineData("get", -1)]
    public async Task Typed_responses_enforce_exact_utf8_body_allowances_before_deserialization(string kind, int allowance)
    {
        using var document = JsonDocument.Parse("{\"error\":\"é😀\"}"); var body = document.RootElement.Clone();
        var bytes = Encoding.UTF8.GetByteCount(body.GetRawText()); Assert.True(bytes > body.GetRawText().Length);
        await using var wire = new Wire(Limits with { BytesPerQuery = bytes + allowance });
        var result = wire.Start(kind, "one"); var frame = wire.Frame(wire.Inputs.Single(), new { }); frame.Body = body; wire.Deliver(frame);
        if (allowance == 0) Assert.Equal("é😀", Error(await result));
        else
        {
            var failure = await Assert.ThrowsAsync<RemoteQueryResponseException>(() => result);
            Assert.False(TransientErrorPolicy.IsTransientException(failure)); Assert.Single(wire.Cancels);
        }
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("search")]
    [InlineData("get")]
    [InlineData("page-search")]
    [InlineData("page-get")]
    public async Task Cancellation_cleans_up_each_protocol_and_late_frames_cannot_complete_its_replacement(string kind)
    {
        await using var wire = new Wire(Limits with { Queries = 1 }); using var stop = new CancellationTokenSource();
        var old = wire.Start(kind, "one", stop.Token); var input = wire.Inputs.Single(); wire.ThrowCancel = true; stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old); Assert.Equal(input.Id, Assert.Single(wire.Cancels).ReplyTo);
        var fresh = wire.Start(kind, "one"); var current = wire.Inputs.Last(); wire.Success(input, "late"); Assert.False(fresh.IsCompleted);
        wire.Success(current, "fresh"); Assert.Null(Error(await fresh));
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("search")]
    [InlineData("get")]
    public async Task Expired_or_invalid_deadlines_do_not_send_or_leak_admission(string kind)
    {
        await using var wire = new Wire(Limits with { Queries = 1 });
        await Assert.ThrowsAsync<TimeoutException>(() => wire.Start(kind, "one", timeout: TimeSpan.Zero)); Assert.Empty(wire.Inputs);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => wire.Start(kind, "one", timeout: TimeSpan.FromMilliseconds(-2))); Assert.Empty(wire.Inputs);
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wire.Start(kind, "one", stop.Token)); Assert.Empty(wire.Inputs);
        var fresh = wire.Start(kind, "one"); wire.Success(wire.Inputs.Single(), "fresh"); Assert.Null(Error(await fresh));
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("search")]
    [InlineData("get")]
    public async Task A_running_deadline_cancels_once_and_releases_capacity_even_if_cancel_delivery_fails(string kind)
    {
        await using var wire = new Wire(Limits with { Queries = 1 }) { ThrowCancel = true };
        await Assert.ThrowsAsync<TimeoutException>(() => wire.Start(kind, "one", timeout: TimeSpan.FromMilliseconds(40)).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Single(wire.Inputs); Assert.Equal(wire.Inputs.Single().Id, Assert.Single(wire.Cancels).ReplyTo);
        var fresh = wire.Start(kind, "one"); wire.Success(wire.Inputs.Last(), "fresh"); Assert.Null(Error(await fresh));
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("search")]
    [InlineData("get")]
    public async Task Send_failure_is_permanent_and_capacity_is_released_for_a_new_call(string kind)
    {
        await using var wire = new Wire(Limits with { Queries = 1 }) { ThrowInput = true };
        var failure = await Assert.ThrowsAsync<RemoteQueryResponseException>(() => wire.Start(kind, "one"));
        Assert.False(TransientErrorPolicy.IsTransientException(failure)); Assert.Single(wire.Inputs);
        wire.ThrowInput = false; var fresh = wire.Start(kind, "one"); wire.Success(wire.Inputs.Last(), "fresh"); Assert.Null(Error(await fresh));
    }

    [Theory]
    [InlineData("tool", "{\"resultJson\":[]}")]
    [InlineData("search", "{\"hits\":\"invalid\"}")]
    [InlineData("get", "{\"messages\":\"invalid\"}")]
    public async Task Malformed_legacy_shape_fails_promptly_and_does_not_strand_the_waiter(string kind, string json)
    {
        await using var wire = new Wire(Limits with { Queries = 1 }); var task = wire.Start(kind, "one");
        using var document = JsonDocument.Parse(json); var frame = wire.Frame(wire.Inputs.Single(), new { }); frame.Body = document.RootElement.Clone(); wire.Deliver(frame);
        await Assert.ThrowsAsync<RemoteQueryResponseException>(() => task.WaitAsync(TimeSpan.FromSeconds(3)));
        var fresh = wire.Start(kind, "one"); wire.Success(wire.Inputs.Last(), "fresh"); Assert.Null(Error(await fresh));
    }

    [Fact]
    public async Task Inflight_session_cleanup_keeps_other_protocols_out_of_the_shared_admission_slot()
    {
        await using var wire = new Wire(Limits with { Queries = 1 }); using var stop = new CancellationTokenSource(); using var release = new ManualResetEventSlim(); var entered = Signal();
        var session = wire.Session("one", stop.Token, _ => { entered.TrySetResult(); release.Wait(); }); var input = wire.Inputs.Single();
        var receive = Task.Run(() => wire.Deliver(wire.Frame(input, new SessionEventBody { Kind = "output", Stream = "text", TextSeq = 1, Chunk = "aGVsZA==" })));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
            await Assert.ThrowsAsync<RemoteQueryResponseException>(() => wire.Start("tool", "two"));
            await Assert.ThrowsAsync<RemoteQueryResponseException>(() => wire.Start("page-get", "two")); Assert.Single(wire.Inputs);
        }
        finally { release.Set(); }
        await receive.WaitAsync(TimeSpan.FromSeconds(3)); var fresh = wire.Start("tool", "two"); wire.Success(wire.Inputs.Last(), "fresh"); Assert.Null(Error(await fresh));
    }

    [Fact]
    public async Task Session_and_tool_replies_share_byte_capacity_and_cancellation_makes_it_available_to_memory()
    {
        var sessionBody = new SessionEventBody { Kind = "output", Stream = "text", TextSeq = 1, Chunk = "aGVsZA==" };
        var bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(sessionBody));
        await using var wire = new Wire(Limits with { TotalBytes = bytes }); using var stop = new CancellationTokenSource();
        var session = wire.Start("session", "one", stop.Token); var input = wire.Inputs.Last(); wire.Deliver(wire.Frame(input, sessionBody));
        var tool = wire.Start("tool", "two"); wire.Success(wire.Inputs.Last(), "tool"); await Assert.ThrowsAsync<RemoteQueryResponseException>(() => tool);
        Assert.False(session.IsCompleted); stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
        var memory = wire.Start("search", "three"); var response = wire.Frame(wire.Inputs.Last(), new { error = "bounded" }); wire.Deliver(response);
        Assert.Equal("bounded", Error(await memory));
    }

    [Fact]
    public async Task Page_character_limit_keeps_its_utf16_semantics_without_allocating_a_diagnostic_copy()
    {
        await using var wire = new Wire(Limits with { BytesPerQuery = 16_000_000, TotalBytes = 32_000_000 });
        var error = new string('é', 4_100_000); var page = wire.Start("page-search", "one");
        using var document = JsonDocument.Parse("{\"error\":\"" + error + "\"}");
        var frame = wire.Frame(wire.Inputs.Last(), new { }); frame.Body = document.RootElement.Clone(); wire.Deliver(frame);
        Assert.Equal(error, Error(await page));
        var oversized = wire.Start("page-get", "one");
        wire.Deliver(wire.Frame(wire.Inputs.Last(), new { error = new string('x', 8_000_001) }));
        await Assert.ThrowsAsync<RemoteQueryResponseException>(() => oversized);
    }

    [Fact]
    public async Task Hosts_without_limits_still_resolve_a_malformed_reply_instead_of_waiting_for_its_timeout()
    {
        await using var wire = new Wire(Limits, legacy: true); var task = wire.Start("get", "one");
        wire.Deliver(wire.Frame(wire.Inputs.Last(), new { messages = "invalid" }));
        await Assert.ThrowsAsync<JsonException>(() => task.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    private static string? Error(object value) => value switch
    {
        RemoteCommandResult result => result.Success ? null : result.Output,
        ToolInvokeResponseBody result => result.Error,
        RememberSearchResponseBody result => result.Error,
        RememberGetResponseBody result => result.Error,
        _ => throw new InvalidOperationException()
    };
    private static string ReplyType(string type) => type switch
    {
        ConnectionMessageTypes.SessionInput => ConnectionMessageTypes.SessionEvent,
        ConnectionMessageTypes.ToolInvoke => ConnectionMessageTypes.ToolInvokeResponse,
        ConnectionMessageTypes.RememberSearch => ConnectionMessageTypes.RememberSearchResponse,
        ConnectionMessageTypes.RememberGet => ConnectionMessageTypes.RememberGetResponse,
        _ => throw new InvalidOperationException()
    };
    private static object SuccessBody(string type, string text) => type switch
    {
        ConnectionMessageTypes.SessionInput => new SessionEventBody { Kind = "status", Chunk = text },
        ConnectionMessageTypes.ToolInvoke => new ToolInvokeResponseBody { ResultJson = text },
        ConnectionMessageTypes.RememberSearch => new RememberSearchResponseBody { Conversations = [new() { StateId = text }] },
        ConnectionMessageTypes.RememberGet => new RememberGetResponseBody { Found = true, ConversationId = text, Messages = [new() { Content = text }] },
        _ => throw new InvalidOperationException()
    };
    private static object FailureBody(string type, string text) => type switch
    {
        ConnectionMessageTypes.ToolInvoke => new ToolInvokeResponseBody { Error = text },
        ConnectionMessageTypes.RememberSearch => new RememberSearchResponseBody { Error = text },
        ConnectionMessageTypes.RememberGet => new RememberGetResponseBody { Error = text },
        _ => throw new InvalidOperationException()
    };
    private static void SetError(object body, string text)
    {
        if (body is ToolInvokeResponseBody tool) tool.Error = text;
        if (body is RememberSearchResponseBody search) search.Error = text;
        if (body is RememberGetResponseBody get) get.Error = text;
    }

    private sealed class Wire : IAsyncDisposable, IRemoteCommandHandler
    {
        private readonly CliHostedWork _host;
        internal readonly RemoteSessionService Sessions;
        private readonly CliMasterMessageRouter _router;
        internal readonly ConcurrentQueue<ConnectionEnvelope> Inputs = new(), Cancels = new(), Routed = new();
        internal bool ThrowInput, ThrowCancel, RouteMissing;
        internal int LocalCalls;
        internal Wire(RemoteQueryResponseLimits limits, bool legacy = false)
        {
            _host = new(default, queryResponseLimits: limits); var identity = new DeviceIdentityService();
            Sessions = new(identity, this, null, null, null, legacy ? null : _host);
            _router = new(() => Sessions.LocalDeviceId, envelope => { Routed.Enqueue(envelope); Sessions.HandleInboundEnvelope(envelope); },
                (_, _, _) => Task.FromResult(false), (_, _, _) => Task.CompletedTask);
            Sessions.OutboundMessageCreated += (_, text) =>
            {
                var input = ConnectionMessageSerializer.DeserializeEnvelope(text)!;
                if (input.Type == ConnectionMessageTypes.SessionCancel) { Cancels.Enqueue(input); if (ThrowCancel) throw new IOException("fixture cancel failure"); return; }
                if (input.Type is not (ConnectionMessageTypes.SessionInput or ConnectionMessageTypes.ToolInvoke or ConnectionMessageTypes.RememberSearch or ConnectionMessageTypes.RememberGet)) return;
                Inputs.Enqueue(input); if (ThrowInput) throw new IOException("fixture send failure");
                if (RouteMissing) _router.RouteAsync(input, null, default).GetAwaiter().GetResult();
            };
        }
        private static async Task<object> Box<T>(Task<T> task) where T : class => await task;
        internal Task<object> Session(string peer, CancellationToken token, Action<string> callback) => Box(Sessions.QueryStreamingAsync(peer, peer,
            new SessionInputBody { Kind = SessionInputBody.KindText, Text = "query" }, callback, cancellationToken: token));
        internal Task<object> Start(string kind, string peer, CancellationToken token = default, TimeSpan? timeout = null) => kind switch
        {
            "session" => Session(peer, token, _ => { }),
            "tool" => Box(Sessions.InvokeRemoteToolAsync(peer, "fixture", "{}", timeout, token)),
            "search" or "page-search" => Box(Sessions.SearchRemoteMemoryAsync(peer,
                new RememberSearchBody { Query = "needle", Page = kind == "page-search" ? new() : null }, timeout, token)),
            "get" or "page-get" => Box(Sessions.GetRemoteConversationAsync(peer,
                new RememberGetBody { ConversationId = "state", Page = kind == "page-get" ? new() : null }, timeout, token)),
            _ => throw new InvalidOperationException()
        };
        internal ConnectionEnvelope Frame(ConnectionEnvelope request, object body, string? source = null, string? type = null) =>
            ConnectionMessageSerializer.CreateEnvelope(type ?? ReplyType(request.Type), source ?? request.TargetDeviceId!, body, Sessions.LocalDeviceId, request.Id);
        internal void Deliver(ConnectionEnvelope envelope) => Sessions.HandleInboundEnvelope(envelope);
        internal void Success(ConnectionEnvelope request, string text) => Deliver(Frame(request, SuccessBody(request.Type, text)));
        public string GetWelcomeText() => "";
        public Task<RemoteCommandResult> ExecuteAsync(string text, CancellationToken cancellationToken = default)
        { LocalCalls++; throw new InvalidOperationException("No local fallback is allowed."); }
        public async ValueTask DisposeAsync() { Sessions.NotifyTransportDisconnected(null, "fixture cleanup"); await _host.DisposeAsync(); Sessions.Dispose(); }
    }
}
