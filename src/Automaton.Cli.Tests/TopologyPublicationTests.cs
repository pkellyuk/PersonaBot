using System.Collections;
using System.Net.WebSockets;
using System.Reflection;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class TopologyPublicationTests
{
    [Fact]
    public async Task A_burst_shares_one_drain_and_only_one_pending_refresh()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var publisher = new CliTopologyPublication(async token =>
        {
            if (Interlocked.Increment(ref calls) == 1) { entered.SetResult(); await release.Task.WaitAsync(token); }
        });
        try
        {
            var first = publisher.Request(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            for (var i = 0; i < 10000; i++) Assert.Same(first, publisher.Request());
            using var waiter = new CancellationTokenSource(); waiter.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(waiter.Token));
            Assert.False(first.IsCompleted);
            release.SetResult(); await first.WaitAsync(TimeSpan.FromSeconds(3)); Assert.Equal(2, calls);
            await publisher.Request().WaitAsync(TimeSpan.FromSeconds(3)); Assert.Equal(3, calls);
        }
        finally { release.TrySetResult(); await publisher.StopAsync(); }
        await publisher.Request(); Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Stop_cancels_the_publisher_and_drains_its_finally_before_returning()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var drained = false;
        var publisher = new CliTopologyPublication(async token =>
        {
            entered.SetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { drained = true; }
        });
        var request = publisher.Request(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await publisher.StopAsync().WaitAsync(TimeSpan.FromSeconds(3)); await request; Assert.True(drained);
        await publisher.StopAsync();
    }

    private static object Field(object value, string name) => value.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(value)!;
    private static Task Publish(CliMasterServerService master) => (Task)typeof(CliMasterServerService).GetMethod("BroadcastTopologyAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(master, [CancellationToken.None])!;
    private static void Add(CliMasterServerService master, string id, WebSocket socket)
    {
        var type = typeof(CliMasterServerService).GetNestedType("AuthenticatedSocket", BindingFlags.NonPublic)!;
        ((IDictionary)Field(master, "_connections"))[id] = Activator.CreateInstance(type, [id, id, "fixture", socket, Array.Empty<string>()])!;
    }
    private sealed class PausedPolicy : IConnectionTopologyPolicy, IDisposable
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new(); private int _calls;
        public bool TryValidate(ConnectionEnvelope envelope, string relay, out string? refusal)
        {
            if (Interlocked.Increment(ref _calls) == 1) { Entered.TrySetResult(); if (!_release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Publication fixture was not released."); }
            return new CliTopologyPolicy().TryValidate(envelope, relay, out refusal);
        }
        internal void Release() => _release.Set();
        public void Dispose() => _release.Dispose();
    }
    private static CliMasterServerService Master(IServiceProvider services, CliSocketSendQueue queue, IConnectionTopologyPolicy policy) => new(services.GetRequiredService<DeviceIdentityService>(), services.GetRequiredService<ConnectionConfigService>(), services.GetRequiredService<ConnectionRuntimeStatusService>(), services.GetRequiredService<DeviceTopologyService>(),
        services.GetRequiredService<IMasterCertificateService>(), services.GetRequiredService<RemoteSessionService>(), sendQueue: queue, topologyPolicy: policy);

    [Fact]
    public async Task A_queued_outbound_callback_from_the_previous_master_lifetime_cannot_repopulate_the_tree_cache()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); var services = (IServiceProvider)Field(app, "_serviceProvider");
        await using var queue = new CliSocketSendQueue(); await using var master = Master(services, queue, new CliTopologyPolicy());
        var old = (CliTopologyPublication)Field(master, "_topologyPublication"); await master.StopAsync();
        var next = new CliTopologyPublication(_ => Task.CompletedTask);
        typeof(CliMasterServerService).GetField("_topologyPublication", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(master, next);
        var envelope = ConnectionMessageSerializer.DeserializeEnvelope(ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.TreeSnapshot, "local-fixture", new { sequence = 7, projects = Array.Empty<object>() }))!;
        var callback = typeof(CliMasterServerService).GetMethod("RouteOutboundForPublicationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await ((Task)callback.Invoke(master, [envelope, old, CancellationToken.None])!);
        Assert.Empty(((CliTreeSnapshotCache)Field(master, "_treeSnapshots")).Peers);
        Assert.Equal(0L, (long)Field(master, "_localTreeSequence"));
    }

    [Fact]
    public async Task Overlapping_publications_cannot_replace_a_newer_membership_with_an_older_snapshot()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); var services = (IServiceProvider)Field(app, "_serviceProvider");
        await using var queue = new CliSocketSendQueue(); using var policy = new PausedPolicy(); await using var master = Master(services, queue, policy);
        using var firstSocket = new QueueProbeSocket(); using var secondSocket = new QueueProbeSocket(); Add(master, "old-peer", firstSocket);
        var first = Task.Run(() => Publish(master)); await policy.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        ((IDictionary)Field(master, "_connections")).Remove("old-peer"); Add(master, "new-peer", secondSocket);
        var second = Publish(master); policy.Release();
        try
        {
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
            var topology = services.GetRequiredService<DeviceTopologyService>().Devices;
            Assert.Contains(topology, device => device.DeviceId == "new-peer"); Assert.DoesNotContain(topology, device => device.DeviceId == "old-peer");
            var sent = secondSocket.Sent.Select(frame => ConnectionMessageSerializer.DeserializeEnvelope(frame.Text)!).Where(envelope => envelope.Type == ConnectionMessageTypes.TopologySnapshot).ToArray();
            var final = ConnectionMessageSerializer.DeserializeBody<TopologySnapshotBody>(sent.Last())!;
            Assert.Contains(final.Devices, device => device.DeviceId == "new-peer"); Assert.DoesNotContain(final.Devices, device => device.DeviceId == "old-peer");
        }
        finally { policy.Release(); await first.WaitAsync(TimeSpan.FromSeconds(3)); }
    }

    [Fact]
    public async Task Stop_drains_active_publication_and_does_not_allow_it_to_restore_devices_after_the_clear()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig()); var services = (IServiceProvider)Field(app, "_serviceProvider");
        await using var queue = new CliSocketSendQueue(); using var policy = new PausedPolicy(); await using var master = Master(services, queue, policy);
        using var socket = new QueueProbeSocket(); Add(master, "retired-peer", socket);
        var publication = Task.Run(() => Publish(master)); await policy.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var stop = master.StopAsync();
        try { Assert.False(stop.IsCompleted, "Stop returned while an admitted publication was still running."); }
        finally { policy.Release(); await Task.WhenAll(stop, publication).WaitAsync(TimeSpan.FromSeconds(3)); }
        Assert.Empty(services.GetRequiredService<DeviceTopologyService>().Devices);
        await Publish(master); Assert.Empty(services.GetRequiredService<DeviceTopologyService>().Devices);
    }
}
