using System.Collections.Concurrent;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

[CollectionDefinition("InboxBridge", DisableParallelization = true)]
public sealed class InboxBridgeCollection { }

[Collection("InboxBridge")]
public sealed class InboxBridgeTests
{
    private sealed class Handler : IRemoteCommandHandler
    {
        public string GetWelcomeText() => "Test";
        public Task<RemoteCommandResult> ExecuteAsync(string commandText, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No commands may execute.");
    }
    private static (RemoteSessionService Sessions, CliInboxOrigins Origins, ConcurrentQueue<ConnectionEnvelope> Sent) Wire()
    {
        var identity = new DeviceIdentityService(); var local = identity.LoadOrCreate().DeviceId;
        var sessions = new RemoteSessionService(identity, new Handler()); var sent = new ConcurrentQueue<ConnectionEnvelope>();
        sessions.OutboundMessageCreated += (_, json) => { var envelope = ConnectionMessageSerializer.DeserializeEnvelope(json)!; if (envelope.Type == ConnectionMessageTypes.InboxAlert) sent.Enqueue(envelope); };
        return (sessions, new CliInboxOrigins(local), sent);
    }

    [Fact]
    public async Task Local_scheduler_style_alerts_are_attributed_and_forwarded_once()
    {
        var wire = Wire(); using var bridge = new CliInboxBridge(wire.Sessions, wire.Origins);
        var item = await new InboxService().AddAsync(new InboxItem { Message = "Scheduler found a change" });
        await Until(() => wire.Sent.Any(envelope => Body(envelope).Id == item.Id));
        Assert.True(wire.Origins.Get(item.Id)!.Local);
        Assert.Single(wire.Sent, envelope => Body(envelope).Id == item.Id);
        Assert.Equal(item.Message, Body(wire.Sent.First(envelope => Body(envelope).Id == item.Id)).Message);
    }

    [Fact]
    public async Task Existing_explicit_question_broadcast_cancels_the_deferred_duplicate()
    {
        var wire = Wire(); using var bridge = new CliInboxBridge(wire.Sessions, wire.Origins);
        var item = await new InboxService().AddAsync(new InboxItem { Message = "Question broadcast" });
        wire.Sessions.BroadcastInboxAlert(item);
        await Task.Delay(350);
        Assert.Single(wire.Sent, envelope => Body(envelope).Id == item.Id);
    }

    [Fact]
    public async Task Received_alert_keeps_its_peer_owner_after_persistence_and_is_not_broadcast_back()
    {
        var wire = Wire(); using var bridge = new CliInboxBridge(wire.Sessions, wire.Origins);
        var item = new InboxItem { Message = "Remote alert", SourceSessionId = "peer-chat" };
        var envelope = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.InboxAlert, "peer-origin", new InboxAlertBody { Item = item }, wire.Origins.LocalDeviceId);
        bridge.OnInbound(null, envelope); wire.Sessions.HandleInboundEnvelope(envelope);
        await UntilAsync(async () => await new InboxService().GetAsync(item.Id) != null);
        await Task.Delay(300);
        Assert.Equal("peer-origin", wire.Origins.Get(item.Id)!.DeviceId);
        Assert.False(wire.Origins.Get(item.Id)!.Local);
        Assert.DoesNotContain(wire.Sent, sent => Body(sent).Id == item.Id);
        var source = await wire.Origins.Source(item); Assert.False(source.Local); Assert.Equal("peer-chat", source.StateId);
        var other = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.InboxAlert, "different-peer", new InboxAlertBody { Item = item }, wire.Origins.LocalDeviceId);
        bridge.OnInbound(null, other); Assert.Equal("peer-origin", wire.Origins.Get(item.Id)!.DeviceId);
    }

    [Fact]
    public async Task Wrong_targets_and_duplicate_ids_cannot_relabel_a_local_alert()
    {
        var wire = Wire(); using var bridge = new CliInboxBridge(wire.Sessions, wire.Origins);
        var local = await new InboxService().AddAsync(new InboxItem { Message = "Local original" });
        bridge.OnInbound(null, ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.InboxAlert, "peer", new InboxAlertBody { Item = local }, wire.Origins.LocalDeviceId));
        Assert.True(wire.Origins.Get(local.Id)!.Local);
        var wrongTarget = new InboxItem { Message = "For someone else" };
        bridge.OnInbound(null, ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.InboxAlert, "peer", new InboxAlertBody { Item = wrongTarget }, "other-device"));
        Assert.Null(wire.Origins.Get(wrongTarget.Id));
    }

    [Fact]
    public async Task Disposing_bridge_stops_pending_forwarding_and_unsubscribes_local_events()
    {
        var wire = Wire(); var bridge = new CliInboxBridge(wire.Sessions, wire.Origins);
        var first = await new InboxService().AddAsync(new InboxItem { Message = "Pending before close" });
        bridge.Dispose(); bridge.Dispose();
        var after = await new InboxService().AddAsync(new InboxItem { Message = "After close" });
        await Task.Delay(350);
        Assert.DoesNotContain(wire.Sent, envelope => Body(envelope).Id == first.Id || Body(envelope).Id == after.Id);
        Assert.Null(wire.Origins.Get(after.Id));
    }
    private static InboxItem Body(ConnectionEnvelope envelope) => ConnectionMessageSerializer.DeserializeBody<InboxAlertBody>(envelope)!.Item;
    [Fact]
    public async Task Attribution_storage_failure_cannot_turn_an_inbound_alert_into_a_local_source()
    {
        var wire = Wire(); using var bridge = new CliInboxBridge(wire.Sessions, wire.Origins);
        var item = new InboxItem { Message = "Unknown owner after storage failure", SourceSessionId = "possibly-colliding-id" };
        var trigger = "fail_origin_" + Guid.NewGuid().ToString("N");
        ConfigDatabase.Instance.Execute($"CREATE TRIGGER {trigger} BEFORE INSERT ON CliInboxOrigins WHEN NEW.ItemId='{item.Id}' BEGIN SELECT RAISE(FAIL,'origin test failure'); END");
        try
        {
            bridge.OnInbound(null, ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.InboxAlert, "peer", new InboxAlertBody { Item = item }, wire.Origins.LocalDeviceId));
            // Simulate eviction from the bounded pending-attribution cache.
            ((Dictionary<string, string>)typeof(CliInboxBridge).GetField("_incoming", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(bridge)!).Clear();
            await new InboxService().AddAsync(item); await Task.Delay(300);
            Assert.Null(wire.Origins.Get(item.Id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => wire.Origins.Source(item));
            Assert.DoesNotContain(wire.Sent, envelope => Body(envelope).Id == item.Id);
        }
        finally { ConfigDatabase.Instance.Execute($"DROP TRIGGER {trigger}"); }
    }
    private static async Task Until(Func<bool> condition) => await UntilAsync(() => Task.FromResult(condition()));
    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(4);
        while (!await condition() && DateTime.UtcNow < end) await Task.Delay(10);
        Assert.True(await condition());
    }
}
