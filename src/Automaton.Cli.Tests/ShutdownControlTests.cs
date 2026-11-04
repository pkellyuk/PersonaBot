using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class ShutdownControlTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Cancellation_cleanup_remains_admissible_while_prior_work_unwinds_and_is_drained_afterwards()
    {
        var host = new CliHostedWork(default); var primary = Signal(); var cleanup = Signal(); var release = Signal();
        Assert.True(host.TryRun("primary", async token =>
        {
            primary.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally
            {
                await Task.Yield();
                Assert.True(host.TryRunCleanup("cancellation frame", async cleanupToken =>
                {
                    Assert.False(cleanupToken.IsCancellationRequested); cleanup.SetResult(); await release.Task.WaitAsync(cleanupToken);
                }));
            }
        }));
        await primary.Task; var drain = host.DisposeAsync().AsTask();
        try { await cleanup.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(drain.IsCompleted); Assert.False(host.TryRun("late business", _ => Task.CompletedTask)); }
        finally { release.TrySetResult(); }
        await drain.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(host.TryRunCleanup("late cleanup", _ => Task.CompletedTask));
    }

    [Fact]
    public async Task Cleanup_lane_has_a_pending_limit_and_a_deadline_independent_of_normal_cancellation()
    {
        var host = new CliHostedWork(default); var release = Signal();
        for (var i = 0; i < 128; i++) Assert.True(host.TryRunCleanup("held control", token => release.Task.WaitAsync(token)));
        Assert.False(host.TryRunCleanup("overflow", _ => throw new Exception("Overflow ran")));
        release.SetResult(); await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Cleanup_send_that_never_finishes_is_cancelled_by_its_own_deadline()
    {
        var host = new CliHostedWork(default); var expired = false;
        Assert.True(host.TryRunCleanup("blocked control", async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { expired = token.IsCancellationRequested; }
        }));
        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8)); Assert.True(expired);
    }

    [Fact]
    public async Task Application_shutdown_sends_correlated_remote_cancel_through_the_master_before_closing_the_socket()
    {
        var app = new Automaton.Cli.Services.Application(new AppConfig());
        var services = (IServiceProvider)typeof(Automaton.Cli.Services.Application).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
        var host = (CliHostedWork)services.GetRequiredService<Automaton.Core.Interfaces.IHostedWork>();
        var sessions = services.GetRequiredService<RemoteSessionService>(); var master = services.GetRequiredService<CliMasterServerService>();
        var sent = new TaskCompletionSource<ConnectionEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<ConnectionEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously); var release = Signal();
        var socket = new Socket(async (envelope, token) =>
        {
            if (envelope.Type == ConnectionMessageTypes.SessionInput) sent.TrySetResult(envelope);
            if (envelope.Type == ConnectionMessageTypes.SessionCancel)
            {
                Assert.False(token.IsCancellationRequested); cancelled.TrySetResult(envelope); await release.Task.WaitAsync(token);
            }
        });
        typeof(CliMasterServerService).GetField("_host", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(master, new HostBuilder().Build());
        var connectionType = typeof(CliMasterServerService).GetNestedType("AuthenticatedSocket", BindingFlags.NonPublic)!;
        var connection = Activator.CreateInstance(connectionType, ["shutdown-peer", "Shutdown peer", "fixture", socket, Array.Empty<string>()])!;
        var connections = typeof(CliMasterServerService).GetField("_connections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(master)!;
        connections.GetType().GetProperty("Item")!.SetValue(connections, connection, ["shutdown-peer"]);
        var query = host.RunAsync("owned peer query", token => sessions.QueryStreamingAsync("shutdown-peer", "Shutdown peer",
            RemoteConversationRequestFactory.CreateStreamingSend("remote-state", "Remote chat", "", "Wait for shutdown"),
            onTextDelta: null, onStreamEvent: null, cancellationToken: token), default);
        var input = await sent.Task.WaitAsync(TimeSpan.FromSeconds(3)); var drain = app.DisposeAsync().AsTask();
        try
        {
            var cancel = await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(drain.IsCompleted); Assert.Equal(WebSocketState.Open, socket.State);
            Assert.Equal("shutdown-peer", cancel.TargetDeviceId); Assert.Equal(input.Id, cancel.ReplyTo);
            Assert.Equal(input.Id, ConnectionMessageSerializer.DeserializeBody<SessionCancelBody>(cancel)!.RequestId);
        }
        finally { release.TrySetResult(); await drain.WaitAsync(TimeSpan.FromSeconds(5)); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query); Assert.NotEqual(WebSocketState.Open, socket.State);
    }

    private sealed class Socket(Func<ConnectionEnvelope, CancellationToken, Task> send) : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        public override WebSocketState State => _state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() => _state = WebSocketState.Closed;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) { _state = WebSocketState.Closed; return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => CloseAsync(closeStatus, statusDescription, cancellationToken);
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            send(ConnectionMessageSerializer.DeserializeEnvelope(Encoding.UTF8.GetString(buffer))!, cancellationToken);
    }
}
