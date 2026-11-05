using System.Collections.Concurrent;
using System.Reflection;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class MemoryPagingHostTests : IRemoteCommandHandler
{
    private int _commands;
    public string GetWelcomeText() => "Test host";
    public Task<RemoteCommandResult> ExecuteAsync(string commandText, CancellationToken cancellationToken = default)
    { Interlocked.Increment(ref _commands); throw new InvalidOperationException("No command execution is allowed in paging"); }

    [Fact]
    public async Task Actual_host_negotiates_and_reads_the_exact_saved_state_without_commands_or_model_execution()
    {
        var state = "page-host-" + Guid.NewGuid().ToString("N");
        var sameSession = "same-session-" + Guid.NewGuid().ToString("N");
        var persistence = new CliConversationPersistence(state); await persistence.LoadStateAsync();
        Assert.True(await persistence.SaveStateAsync(new() { SessionId = sameSession, Directory = CliTestEnvironment.HomeDirectory,
            Messages = [new() { Id = "owner-message", Role = "user", Content = "Exact owner history" }] }));
        var other = new CliConversationPersistence(state + "-other"); await other.LoadStateAsync();
        Assert.True(await other.SaveStateAsync(new() { SessionId = sameSession, Directory = CliTestEnvironment.HomeDirectory,
            Messages = [new() { Id = "other-message", Role = "user", Content = "Wrong session namesake" }] }));
        var host = new RemoteSessionService(new DeviceIdentityService(), this);
        var replies = Capture(host);
        var probe = Request(host, new RememberSearchBody { Query = "probe", Page = new() { Probe = true } });
        host.HandleInboundEnvelope(probe);
        var capability = ConnectionMessageSerializer.DeserializeBody<RememberSearchResponseBody>(await Reply(replies, probe.Id))!;
        Assert.True(capability.Page!.SupportsHistory);
        var get = Request(host, new RememberGetBody { ConversationId = "__bounded_history__", MaxMessages = 1,
            Page = new() { StateId = state, MessageId = "owner-message", MaxChars = 5 } });
        host.HandleInboundEnvelope(get);
        var history = ConnectionMessageSerializer.DeserializeBody<RememberGetResponseBody>(await Reply(replies, get.Id))!;
        Assert.True(history.Found); Assert.Equal(state, history.Page!.Data!.StateId);
        Assert.Equal("Exact", Assert.Single(history.Page.Data.Messages).Content);
        Assert.True(history.Page.Data.Messages[0].HasMoreContent);
        Assert.Equal(0, _commands);
        Assert.Empty(history.Messages); Assert.Null(history.Transcript);
    }

    [Fact]
    public async Task Unknown_versions_oversized_requests_and_busy_capacity_return_correlated_errors()
    {
        var host = new RemoteSessionService(new DeviceIdentityService(), this); var replies = Capture(host);
        var unknown = Request(host, new RememberSearchBody { Query = "probe", Page = new() { Version = 2, Probe = true } });
        host.HandleInboundEnvelope(unknown);
        Assert.Contains("Unsupported", ConnectionMessageSerializer.DeserializeBody<RememberSearchResponseBody>(await Reply(replies, unknown.Id))!.Error);
        var oversized = Request(host, new RememberSearchBody { Query = new string('x', 70000), Page = new() { Probe = true } });
        host.HandleInboundEnvelope(oversized);
        Assert.Contains("too large", ConnectionMessageSerializer.DeserializeBody<RememberSearchResponseBody>(await Reply(replies, oversized.Id))!.Error);
        await Until(() => Active(host).Count == 0);
        var slots = (SemaphoreSlim)host.GetType().GetField("_memoryPageSlots", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host)!;
        Assert.True(slots.Wait(0)); Assert.True(slots.Wait(0)); Assert.True(slots.Wait(0)); Assert.True(slots.Wait(0));
        try
        {
            var busy = Request(host, new RememberSearchBody { Query = "probe", Page = new() { Probe = true } });
            host.HandleInboundEnvelope(busy);
            Assert.Contains("busy", ConnectionMessageSerializer.DeserializeBody<RememberSearchResponseBody>(await Reply(replies, busy.Id))!.Error);
            Assert.Equal("reader", (await Reply(replies, busy.Id)).TargetDeviceId);
        }
        finally { slots.Release(4); }
        var retried = Request(host, new RememberSearchBody { Query = "probe", Page = new() { Probe = true } });
        host.HandleInboundEnvelope(retried);
        Assert.True(ConnectionMessageSerializer.DeserializeBody<RememberSearchResponseBody>(await Reply(replies, retried.Id))!.Page!.SupportsSearch);
        Assert.Equal(0, _commands);
    }

    [Fact]
    public async Task Foreign_targets_and_broadcasts_do_not_start_reads_and_cancellation_requires_the_requesting_peer()
    {
        var host = new RemoteSessionService(new DeviceIdentityService(), this); var replies = Capture(host);
        host.HandleInboundEnvelope(Request(host, new RememberSearchBody { Query = "probe", Page = new() { Probe = true } }, "other-host"));
        host.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.RememberSearch, "reader",
            new RememberSearchBody { Query = "probe", Page = new() { Probe = true } }));
        Assert.Equal(0, Active(host).Count); Assert.Empty(replies);
        var key = ("reader", "active-read"); using var lifetime = new CancellationTokenSource();
        Active(host).Add(key, lifetime);
        try
        {
            host.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionCancel, "different-reader",
                new SessionCancelBody { RequestId = "active-read" }, host.LocalDeviceId));
            Assert.False(lifetime.IsCancellationRequested);
            host.HandleInboundEnvelope(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionCancel, "reader",
                new SessionCancelBody { RequestId = "active-read" }, host.LocalDeviceId));
            Assert.True(lifetime.IsCancellationRequested);
        }
        finally { Active(host).Remove(key); }
        var valid = Request(host, new RememberSearchBody { Query = "probe", Page = new() { Probe = true } });
        host.HandleInboundEnvelope(valid); await Reply(replies, valid.Id);
        Assert.Equal(0, _commands);
    }

    private static ConcurrentQueue<ConnectionEnvelope> Capture(RemoteSessionService host)
    {
        var replies = new ConcurrentQueue<ConnectionEnvelope>();
        host.OutboundMessageCreated += (_, json) => replies.Enqueue(ConnectionMessageSerializer.DeserializeEnvelope(json)!);
        return replies;
    }
    private static ConnectionEnvelope Request<T>(RemoteSessionService host, T body, string? target = null)
    {
        var envelope = ConnectionMessageSerializer.CreateEnvelope(body is RememberGetBody ? ConnectionMessageTypes.RememberGet : ConnectionMessageTypes.RememberSearch,
            "reader", body, target ?? host.LocalDeviceId);
        return ConnectionMessageSerializer.DeserializeEnvelope(ConnectionMessageSerializer.Serialize(envelope))!;
    }
    private static Dictionary<(string Peer, string Id), CancellationTokenSource> Active(RemoteSessionService host)
        => (Dictionary<(string, string), CancellationTokenSource>)host.GetType().GetField("_activeMemoryPages", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host)!;
    private static async Task<ConnectionEnvelope> Reply(ConcurrentQueue<ConnectionEnvelope> replies, string id)
    {
        await Until(() => replies.Any(item => item.ReplyTo == id)); return replies.Single(item => item.ReplyTo == id);
    }
    private static async Task Until(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < end) await Task.Delay(10);
        Assert.True(condition());
    }
}
