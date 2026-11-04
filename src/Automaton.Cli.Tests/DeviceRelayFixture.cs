using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Automaton.Cli.Tests;

/// <summary>Actual TLS/WebSocket relay, entirely loopback and synthetic.</summary>
internal sealed class DeviceRelayFixture : IAsyncDisposable
{
    internal const string Key = "fixture-pairing-secret";
    internal const string RelayId = "fixture-relay";
    private readonly WebApplication _server;
    private readonly X509Certificate2 _certificate;
    internal readonly ConcurrentQueue<ConnectionEnvelope> Received = new();
    internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _failure;
    internal Uri Endpoint { get; private set; } = null!;
    internal string Pin => _certificate.GetCertHashString(HashAlgorithmName.SHA256);
    internal CliDeviceConnection Settings => new(true, ConnectionMode.Slave, Endpoint, Key, Pin, false);

    private DeviceRelayFixture(WebApplication server, X509Certificate2 certificate) { _server = server; _certificate = certificate; }

    internal static async Task<DeviceRelayFixture> Start(Func<DeviceRelayFixture, WebSocket, string, CancellationToken, Task>? action = null, bool staleFirst = false)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
        var server = builder.Build(); var fixture = new DeviceRelayFixture(server, certificate); server.UseWebSockets();
        server.Run(async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            try
            {
                var hello = await fixture.Read(socket, context.RequestAborted) ?? throw new IOException("No fixture hello.");
                await Send(socket, ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.AuthChallenge, RelayId,
                    new AuthChallengeBody { Nonce = "fixture-nonce" }, hello.SourceDeviceId, hello.Id), context.RequestAborted);
                var auth = await fixture.Read(socket, context.RequestAborted);
                if (auth == null) return;
                var proof = ConnectionMessageSerializer.DeserializeBody<AuthResponseBody>(auth)!;
                if (!ConnectionAuthService.VerifySignature(Key, "fixture-nonce", hello.SourceDeviceId, proof.TimestampUtc, proof.Signature))
                {
                    await Send(socket, ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.Error, RelayId,
                        new ErrorBody { Message = "fixture-pairing-secret authentication failure" }, hello.SourceDeviceId, auth.Id), context.RequestAborted);
                    return;
                }
                await Send(socket, ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.RegisterAck, RelayId,
                    new RegisterAckBody { MasterDeviceId = RelayId }, hello.SourceDeviceId, auth.Id), context.RequestAborted);
                if (staleFirst) await Send(socket, Topology(hello.SourceDeviceId, includeSelf: false), context.RequestAborted);
                await Send(socket, Topology(hello.SourceDeviceId), context.RequestAborted);
                if (action != null) await action(fixture, socket, hello.SourceDeviceId, context.RequestAborted);
                while (await fixture.Read(socket, context.RequestAborted) != null) { }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException) { }
            catch (Exception ex) { fixture._failure = ex; }
            finally { fixture.Closed.TrySetResult(); }
        });
        await server.StartAsync();
        fixture.Endpoint = new Uri(server.Urls.Single().Replace("https://", "wss://") + "/ws");
        return fixture;
    }

    internal static ConnectionEnvelope Topology(string client, bool includeSelf = true, bool includeTarget = true)
    {
        var devices = new List<ConnectedDeviceInfo> { Device(RelayId, "master"), Device("fixture-other") };
        if (includeTarget) devices.Add(Device("fixture-peer"));
        if (includeSelf) devices.Add(Device(client));
        return ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.TopologySnapshot, RelayId,
            new TopologySnapshotBody { MasterDeviceId = RelayId, Devices = devices });
    }
    internal static ConnectedDeviceInfo Device(string id, string role = "slave") => new() { DeviceId = id, DeviceName = id, Platform = "fixture", Role = role, Status = "online", Capabilities = [] };

    internal async Task<ConnectionEnvelope?> Read(WebSocket socket, CancellationToken token)
    {
        using var bytes = new MemoryStream(); var buffer = new byte[65536];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            bytes.Write(buffer, 0, result.Count); if (result.EndOfMessage) break;
            if (bytes.Length > 65536) throw new IOException("Fixture outbound request too large.");
        }
        var message = ConnectionMessageSerializer.DeserializeEnvelope(Encoding.UTF8.GetString(bytes.ToArray()))!;
        Received.Enqueue(message); if (message.Type == ConnectionMessageTypes.GetTree) Requested.TrySetResult();
        return message;
    }

    internal static Task Send(WebSocket socket, ConnectionEnvelope envelope, CancellationToken token) =>
        socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(ConnectionMessageSerializer.Serialize(envelope))), WebSocketMessageType.Text, true, token);

    internal static ConnectionEnvelope Tree(string client, ConnectionEnvelope request, string source = "fixture-peer", string? reply = null) =>
        ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.TreeResponse, source,
            new TreeResponseBody { Revision = 7, SessionId = "fixture-session", Snapshot = new()
            {
                Projects = [new() { Id = "project", Name = "private name omitted", Path = "private path omitted" }],
                Threads = [new() { Id = "thread", ProjectId = "project" }]
            } }, client, reply ?? request.Id);

    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await _server.StopAsync(deadline.Token); } finally { await _server.DisposeAsync(); _certificate.Dispose(); }
        if (_failure != null) throw new InvalidOperationException("Device relay fixture failed.", _failure);
    }
}
