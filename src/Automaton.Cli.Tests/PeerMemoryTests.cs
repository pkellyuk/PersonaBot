using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class PeerMemoryTests
{
    [Fact]
    public async Task Negotiated_search_and_exact_history_use_bounded_read_only_RPCs_and_keep_peer_identity()
    {
        using var wire = new PeerMemoryWire();
        var request = new CliSearchRequest("needle", "peer-project", "active", "all", 20, default, wire.Peer);
        var result = await wire.Client.SearchAsync(wire.Peer, request, default);
        Assert.Equal("peer", result.Owner); Assert.Equal(5, result.Hits.Count); Assert.False(result.HasMore);
        Assert.All(result.Hits, hit => Assert.Equal(wire.StateId, hit.StateId));
        var read = await wire.Client.HistoryAsync(wire.Peer, new(wire.StateId, MessageId: "m23", Peer: wire.Peer), default);
        Assert.Equal("Peer body m23", Assert.Single(read.Messages).Content); Assert.Equal("peer", read.Owner);
        var get = ConnectionMessageSerializer.DeserializeBody<RememberGetBody>(Assert.Single(wire.Requests, item => item.Type == ConnectionMessageTypes.RememberGet))!;
        Assert.False(get.Transcript); Assert.Equal(1, get.MaxMessages); Assert.Equal("__bounded_history__", get.ConversationId);
        Assert.Equal(4000, get.Page!.MaxChars); Assert.Equal(20, get.Page.Limit); Assert.Equal(wire.StateId, get.Page.StateId);
        Assert.Equal(0, wire.LocalCalls);
        Assert.DoesNotContain(wire.Requests, item => item.Type == ConnectionMessageTypes.SessionInput);
    }

    [Fact]
    public async Task Registered_project_filter_preserves_legacy_folder_metadata_in_search_hits()
    {
        using var wire = new PeerMemoryWire();
        var folder = "C:/peer/project α/" + new string('x', 4078);
        Assert.Equal(4096, folder.Length);
        wire.SearchFault = response => response.Page!.Hits.ForEach(hit =>
        {
            hit.ProjectId = folder;
            hit.Timestamp = new string('t', 128);
        });
        var result = await wire.Client.SearchAsync(wire.Peer, new("needle", "Registered project", "active", "all", 20, default, wire.Peer), default);
        Assert.All(result.Hits, hit => { Assert.Equal(folder, hit.ProjectId); Assert.Equal(128, hit.Timestamp!.Length); });
        var search = ConnectionMessageSerializer.DeserializeBody<RememberSearchBody>(wire.Requests.Last())!;
        Assert.Equal("Registered project", search.Page!.Project);
        Assert.Equal(0, wire.LocalCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Optional_peer_timestamps_use_empty_metadata_without_losing_hit_ownership(string? timestamp)
    {
        using var wire = new PeerMemoryWire { IncludeExplicitNulls = true };
        wire.SearchFault = response => response.Page!.Hits.ForEach(hit => hit.Timestamp = timestamp!);
        var result = await wire.Client.SearchAsync(wire.Peer, new("needle", null, "active", "all", 20, default, wire.Peer), default);
        Assert.NotEmpty(result.Hits);
        Assert.All(result.Hits, hit =>
        {
            Assert.Equal(string.Empty, hit.Timestamp);
            Assert.Equal(wire.StateId, hit.StateId);
        });
        Assert.Equal("peer", result.Owner);
        Assert.Equal(0, wire.LocalCalls);
        Assert.DoesNotContain(wire.Requests, item => item.Type == ConnectionMessageTypes.SessionInput);
    }

    [Fact]
    public async Task Serialized_peer_pages_preserve_Unicode_plus_signs_newlines_and_scalar_content_offsets()
    {
        using var wire = new PeerMemoryWire();
        const string content = "α+😀\n<html>literal</html>";
        wire.HistoryFault = response => response.Page!.Data = response.Page.Data! with
        { Messages = [response.Page.Data.Messages[0] with { Content = content, ContentLength = content.EnumerateRunes().Count() }] };
        var history = await wire.Client.HistoryAsync(wire.Peer, new(wire.StateId), default);
        Assert.Equal(content, Assert.Single(history.Messages).Content);
        var search = await wire.Client.SearchAsync(wire.Peer, new("α+😀", null, "active", "all", 20, default), default);
        Assert.All(search.Hits, hit => Assert.StartsWith("α+😀", hit.MarkedSnippet));
    }

    [Fact]
    public async Task Legacy_peer_is_refused_after_one_safe_probe_without_a_full_transcript_or_command_request()
    {
        using var wire = new PeerMemoryWire { Legacy = true };
        await Assert.ThrowsAsync<NotSupportedException>(() => wire.Client.HistoryAsync(wire.Peer, new(wire.StateId, Peer: wire.Peer), default));
        var request = Assert.Single(wire.Requests);
        Assert.Equal(ConnectionMessageTypes.RememberSearch, request.Type);
        var body = ConnectionMessageSerializer.DeserializeBody<RememberSearchBody>(request)!;
        Assert.StartsWith("__memory_page_capability_", body.Query); Assert.Equal(1, body.MaxResults); Assert.False(body.Detailed);
        Assert.Equal(0, wire.LocalCalls);
    }

    [Fact]
    public async Task Wrong_peer_target_and_request_replies_are_ignored_until_the_correlated_owner_reply_arrives()
    {
        using var wire = new PeerMemoryWire();
        wire.OnRequest = request =>
        {
            wire.ReplyDefault(request, source: "other-peer");
            wire.ReplyDefault(request, target: "other-target");
            wire.ReplyDefault(request, replyTo: "old-request");
            wire.ReplyDefault(request);
        };
        var result = await wire.Client.HistoryAsync(wire.Peer, new(wire.StateId, Peer: wire.Peer), default);
        Assert.Equal("peer", result.Owner); Assert.Single(result.Messages); Assert.Equal(2, wire.Requests.Count);
    }

    [Fact]
    public async Task Timeout_cancels_its_exact_read_and_late_replies_cannot_complete_a_new_page()
    {
        using var wire = new PeerMemoryWire(); ConnectionEnvelope? old = null;
        wire.OnRequest = request =>
        {
            if (ConnectionMessageSerializer.DeserializeBody<RememberSearchBody>(request)?.Page?.Probe == true) wire.ReplyDefault(request);
            else old = request;
        };
        var shortWait = new CliPeerMemoryClient(wire.Sessions, TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAsync<TimeoutException>(() => shortWait.SearchAsync(wire.Peer, new("old", null, "active", "all", 0, default, wire.Peer), default));
        Assert.NotNull(old); Assert.Equal(old!.Id, Assert.Single(wire.Cancels).ReplyTo);
        wire.OnRequest = request => { wire.ReplyDefault(old); wire.ReplyDefault(request); };
        var fresh = await wire.Client.SearchAsync(wire.Peer, new("fresh", null, "active", "all", 20, default, wire.Peer), default);
        Assert.All(fresh.Hits, hit => Assert.StartsWith("fresh", hit.MarkedSnippet));
    }

    [Fact]
    public async Task Precancelled_reads_and_self_targets_never_transmit_a_request()
    {
        using var wire = new PeerMemoryWire(); using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wire.Client.HistoryAsync(wire.Peer, new(wire.StateId, Peer: wire.Peer), cancelled.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => wire.Client.HistoryAsync(new(wire.Sessions.LocalDeviceId, "Self"), new(wire.StateId), default));
        Assert.Throws<ArgumentException>(() => wire.Client.Resolve("self"));
        Assert.Empty(wire.Requests);
    }

    [Fact]
    public void Duplicate_peer_names_require_an_exact_id_and_never_select_the_first_namesake()
    {
        ConnectedDeviceInfo[] peers = [new() { DeviceId = "first", DeviceName = "Shared" }, new() { DeviceId = "second", DeviceName = "SHARED" }];
        Assert.Throws<ArgumentException>(() => CliPeerMemoryClient.ResolveKnown(peers, "shared"));
        Assert.Equal("second", CliPeerMemoryClient.ResolveKnown(peers, "second")!.DeviceId);
        Assert.Null(CliPeerMemoryClient.ResolveKnown(peers, "unknown"));
    }

    [Theory]
    [InlineData("state")]
    [InlineData("message")]
    [InlineData("offset")]
    [InlineData("window")]
    [InlineData("store")]
    [InlineData("version")]
    [InlineData("rows")]
    public async Task Mismatched_or_oversized_history_is_refused(string fault)
    {
        using var wire = new PeerMemoryWire();
        wire.HistoryFault = response =>
        {
            var page = response.Page!; var data = page.Data!;
            page.Data = fault switch
            {
                "state" => data with { StateId = "local-namesake" },
                "message" => data with { Messages = [data.Messages[0] with { MessageId = "wrong-message" }] },
                "offset" => data with { Offset = 20 },
                "window" => data with { Messages = [data.Messages[0] with { Content = new string('x', 4001), ContentLength = 4001 }] },
                "store" => data with { Store = "chapters" },
                "rows" => data with { Messages = Enumerable.Repeat(data.Messages[0], 21).ToList() },
                _ => data
            };
            if (fault == "version") page.Request = page.Request! with { Version = 2 };
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => wire.Client.HistoryAsync(wire.Peer, new(wire.StateId, MessageId: "m0", Peer: wire.Peer), default));
        Assert.Equal(0, wire.LocalCalls);
    }

    [Theory]
    [InlineData("query")]
    [InlineData("scope")]
    [InlineData("duplicate")]
    [InlineData("state")]
    [InlineData("origin")]
    [InlineData("snippet")]
    [InlineData("rows")]
    [InlineData("freshness")]
    [InlineData("project-metadata")]
    [InlineData("timestamp-metadata")]
    public async Task Mismatched_or_oversized_search_is_refused(string fault)
    {
        using var wire = new PeerMemoryWire();
        wire.SearchFault = response =>
        {
            var page = response.Page!;
            if (fault == "query") page.Query = "another query";
            if (fault == "scope") page.Request = page.Request! with { Archive = "archived" };
            if (fault == "duplicate") page.Hits[1] = page.Hits[0];
            if (fault == "state") page.Hits[0].StateId = "";
            if (fault == "origin") page.Hits[0].Origin = "compressed";
            if (fault == "snippet") page.Hits[0].MarkedSnippet = new string('x', 1601);
            if (fault == "rows") page.Hits.Add(page.Hits[0]);
            if (fault == "freshness") page.Freshness = "unchecked";
            if (fault == "project-metadata") page.Hits[0].ProjectId = new string('x', 4097);
            if (fault == "timestamp-metadata") page.Hits[0].Timestamp = new string('t', 129);
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => wire.Client.SearchAsync(wire.Peer, new("needle", null, "active", "raw", 0, default, wire.Peer), default));
        Assert.Equal(0, wire.LocalCalls);
    }

    [Fact]
    public async Task Transport_failure_and_malformed_response_do_not_leave_pending_RPCs()
    {
        using var wire = new PeerMemoryWire();
        wire.OnRequest = _ => throw new IOException("Disconnected");
        await Assert.ThrowsAsync<IOException>(() => wire.Client.HistoryAsync(wire.Peer, new(wire.StateId), default));
        Assert.Equal(0, Pending(wire.Sessions, "_pendingRememberSearches"));
        wire.OnRequest = request => wire.Sessions.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.RememberSearchResponse, "peer", new { page = "invalid" }, wire.Sessions.LocalDeviceId, request.Id));
        await Assert.ThrowsAsync<InvalidDataException>(() => wire.Client.HistoryAsync(wire.Peer, new(wire.StateId), default));
        Assert.Equal(0, Pending(wire.Sessions, "_pendingRememberSearches"));
    }

    private static int Pending(object value, string field) => ((System.Collections.IDictionary)value.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value)!).Count;
}

internal sealed class PeerMemoryWire : IRemoteCommandHandler, IDisposable
{
    internal RemoteSessionService Sessions { get; }
    internal CliPeerMemoryClient Client { get; }
    internal CliRemoteInteractionBridge Bridge { get; }
    internal CliRemoteConversationClient Conversations { get; }
    internal CliPeerTarget Peer { get; } = new("peer", "Peer");
    internal string StateId = "shared-state";
    internal bool Legacy;
    internal int LocalCalls;
    private readonly ConcurrentQueue<ConnectionEnvelope> _requests = new(), _cancels = new();
    internal IReadOnlyList<ConnectionEnvelope> Requests => _requests.ToArray();
    internal IReadOnlyList<ConnectionEnvelope> Cancels => _cancels.ToArray();
    internal Action<ConnectionEnvelope>? OnRequest;
    internal Action<RememberSearchResponseBody>? SearchFault;
    internal bool IncludeExplicitNulls;
    internal Action<RememberGetResponseBody>? HistoryFault;
    internal PeerMemoryWire()
    {
        Sessions = new(new DeviceIdentityService(), this); Client = new(Sessions, TimeSpan.FromSeconds(3));
        Bridge = new(Sessions.LocalDeviceId, (_, _) => throw new InvalidOperationException("Unexpected permission prompt"),
            (_, _) => throw new InvalidOperationException("Unexpected question"), Sessions.SendRemotePermissionResponse, Sessions.SendRemoteQuestionResponse);
        Conversations = new(Sessions, Bridge);
        Sessions.OutboundMessageCreated += Transport;
        Sessions.OutboundMessageCreated += Bridge.OnOutbound;
    }
    private void Transport(object? sender, string json)
    {
        var request = ConnectionMessageSerializer.DeserializeEnvelope(json)!;
        if (request.Type == ConnectionMessageTypes.SessionCancel) { _cancels.Enqueue(request); return; }
        _requests.Enqueue(request);
        if (OnRequest != null) OnRequest(request); else ReplyDefault(request);
    }
    internal void ReplyDefault(ConnectionEnvelope request, string? source = null, string? target = null, string? replyTo = null)
    {
        object body; string response;
        if (request.Type == ConnectionMessageTypes.RememberSearch)
        {
            var input = ConnectionMessageSerializer.DeserializeBody<RememberSearchBody>(request)!;
            var page = new MemorySearchPageResponse { Request = input.Page, Query = input.Query, SupportsSearch = true, SupportsHistory = true };
            if (input.Page?.Probe != true)
            {
                page.Freshness = "current"; page.HasMore = input.Page!.Offset == 0;
                page.Hits = Enumerable.Range(input.Page.Offset, input.Page.Offset == 0 ? 20 : 5).Select(i => new RememberSearchHitBody
                { StateId = StateId, ConversationId = "peer-session", MessageId = "m" + i, MessageIndex = i, Role = "assistant", Source = "chat", Origin = "raw", MarkedSnippet = input.Query + " " + i }).ToList();
                page.Chats[StateId] = new("Peer chat", input.Page.Archive == "archived");
            }
            var result = new RememberSearchResponseBody { Page = Legacy ? null : page };
            if (input.Page?.Probe != true) SearchFault?.Invoke(result);
            body = result; response = ConnectionMessageTypes.RememberSearchResponse;
        }
        else if (request.Type == ConnectionMessageTypes.RememberGet)
        {
            var input = ConnectionMessageSerializer.DeserializeBody<RememberGetBody>(request)!;
            var text = "Peer body " + (input.Page!.MessageId ?? "m0");
            var result = new RememberGetResponseBody { Found = true, Page = new() { Request = input.Page,
                Data = new(input.Page.StateId, 7, input.Page.Chapters ? "chapters" : "full", input.Page.Offset, input.Page.Limit, false,
                    [new(input.Page.MessageId ?? "m0", 0, "assistant", text, input.Page.ContentOffset, input.Page.ContentOffset + text.Length, false, false, false)]) } };
            HistoryFault?.Invoke(result); body = result; response = ConnectionMessageTypes.RememberGetResponse;
        }
        else if (request.Type == ConnectionMessageTypes.SessionInput)
        {
            var input = ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(request)!;
            if (input.Kind != SessionInputBody.KindConversationGet) throw new InvalidOperationException("Unexpected mutating command in peer fixture.");
            body = new SessionEventBody { Kind = "status", Chunk = JsonSerializer.Serialize(new RemoteConversationTranscript
                { StateId = input.StateId!, SessionId = "peer-session", Directory = "/peer/owner", Worktree = "/peer/owner", Revision = 7,
                    Messages = [new() { Id = "m0", Role = "assistant", Content = "Peer canonical transcript" }] }) };
            response = ConnectionMessageTypes.SessionEvent;
        }
        else throw new InvalidOperationException("Unexpected command/model request in the read-only memory client.");
        // JsonElement preserves explicit null JSON members, unlike our normal
        // serializer's omission of null CLR properties. Peers need not use our
        // serializer and may send either representation on the wire.
        object wireBody = IncludeExplicitNulls ? JsonSerializer.SerializeToElement(body) : body;
        var created = ConnectionMessageSerializer.CreateEnvelope(response, source ?? "peer", wireBody, target ?? Sessions.LocalDeviceId, replyTo ?? request.Id);
        var reply = ConnectionMessageSerializer.DeserializeEnvelope(ConnectionMessageSerializer.Serialize(created))!;
        Bridge.OnInbound(null, reply); Sessions.HandleInboundEnvelope(reply);
    }
    public string GetWelcomeText() => "Read-only fixture";
    public Task<RemoteCommandResult> ExecuteAsync(string commandText, CancellationToken cancellationToken = default)
    { LocalCalls++; throw new InvalidOperationException("Local commands must not execute"); }
    public void Dispose() { Sessions.OutboundMessageCreated -= Transport; Sessions.OutboundMessageCreated -= Bridge.OnOutbound; Bridge.Dispose(); }
}
