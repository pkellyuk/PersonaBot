using System.Net.WebSockets;
using System.Text;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class DeviceInspectorTests
{
    [Fact]
    public async Task Listing_uses_fresh_topology_an_ephemeral_non_serving_identity_and_no_peer_requests()
    {
        await using var fixture = await DeviceRelayFixture.Start(staleFirst: true);
        CliDeviceInspection result;
        await using (var client = new CliDeviceInspector()) result = await client.InspectAsync(fixture.Settings, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(DeviceRelayFixture.RelayId, result.MasterDeviceId); Assert.Equal(3, result.Devices.Count);
        Assert.DoesNotContain(result.Devices, device => device.DeviceId.StartsWith("cli-inspect-"));
        Assert.Equal(new[] { ConnectionMessageTypes.RegisterHello, ConnectionMessageTypes.AuthResponse }, fixture.Received.Select(item => item.Type));
        var hello = fixture.Received.First(); Assert.StartsWith("cli-inspect-", hello.SourceDeviceId);
        Assert.Empty(ConnectionMessageSerializer.DeserializeBody<RegisterHelloBody>(hello)!.Capabilities);
    }

    [Fact]
    public async Task Selected_peer_check_sends_one_exact_request_and_ignores_unrelated_replies_and_inbound_commands()
    {
        var marker = Path.Combine(CliTestEnvironment.HomeDirectory, "inspection-must-not-execute-" + Guid.NewGuid().ToString("N"));
        await using var fixture = await DeviceRelayFixture.Start(async (relay, socket, client, token) =>
        {
            var request = (await relay.Read(socket, token))!; Assert.Equal(ConnectionMessageTypes.GetTree, request.Type); Assert.Equal("fixture-peer", request.TargetDeviceId);
            await DeviceRelayFixture.Send(socket, DeviceRelayFixture.Tree(client, request, source: "fixture-other"), token);
            await DeviceRelayFixture.Send(socket, DeviceRelayFixture.Tree(client, request, reply: "unrelated-request"), token);
            await DeviceRelayFixture.Send(socket, ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionInput, "fixture-other",
                new SessionInputBody { Kind = "text", Text = "write " + marker }, client), token);
            await DeviceRelayFixture.Send(socket, ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.Ping, DeviceRelayFixture.RelayId, new { ok = true }, client), token);
            await DeviceRelayFixture.Send(socket, DeviceRelayFixture.Tree(client, request), token);
        });
        CliDeviceInspection result;
        await using (var client = new CliDeviceInspector()) result = await client.InspectAsync(fixture.Settings, "fixture-peer", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, result.Projects); Assert.Equal(1, result.Chats); Assert.Equal("fixture-peer", Assert.Single(result.Devices).DeviceId);
        Assert.Single(fixture.Received, message => message.Type == ConnectionMessageTypes.GetTree);
        Assert.DoesNotContain(fixture.Received, message => message.TargetDeviceId == "fixture-other"); Assert.False(File.Exists(marker));
        Assert.Contains(fixture.Received, message => message.Type == ConnectionMessageTypes.Pong);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("FIXTURE-PEER")]
    public async Task Absent_or_case_mismatched_devices_never_fall_back_or_send_a_peer_request(string id)
    {
        await using var fixture = await DeviceRelayFixture.Start();
        await using (var client = new CliDeviceInspector()) await Assert.ThrowsAsync<CliDeviceUnavailableException>(() => client.InspectAsync(fixture.Settings, id, CancellationToken.None));
        Assert.DoesNotContain(fixture.Received, envelope => envelope.Type == ConnectionMessageTypes.GetTree);
    }

    [Fact]
    public async Task Cancellation_drains_the_pending_request_and_closes_the_owned_socket()
    {
        await using var fixture = await DeviceRelayFixture.Start(); using var stop = new CancellationTokenSource();
        await using (var client = new CliDeviceInspector())
        {
            var pending = client.InspectAsync(fixture.Settings, "fixture-peer", stop.Token);
            await fixture.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5)); stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        await fixture.Closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(fixture.Received, message => message.Type == ConnectionMessageTypes.GetTree);
    }

    [Fact]
    public async Task A_wrong_certificate_pin_is_never_learned_or_accepted()
    {
        await using var fixture = await DeviceRelayFixture.Start(); await using var client = new CliDeviceInspector();
        await Assert.ThrowsAsync<WebSocketException>(() => client.InspectAsync(fixture.Settings with { Pin = new string('0', 64) }, null, CancellationToken.None));
        Assert.Empty(fixture.Received);
    }

    [Fact]
    public async Task An_unpinned_inspection_accepts_the_self_signed_relay_like_the_desktop()
    {
        await using var fixture = await DeviceRelayFixture.Start(); await using var client = new CliDeviceInspector();
        var inspection = await client.InspectAsync(fixture.Settings with { Pin = null }, null, CancellationToken.None);
        Assert.NotNull(inspection);
        Assert.Contains(fixture.Received, envelope => envelope.Type == ConnectionMessageTypes.RegisterHello);
    }

    [Fact]
    public async Task A_peer_leaving_after_the_single_request_is_unavailable_without_retry()
    {
        await using var fixture = await DeviceRelayFixture.Start(async (relay, socket, client, token) =>
        {
            await relay.Read(socket, token); await DeviceRelayFixture.Send(socket, DeviceRelayFixture.Topology(client, includeTarget: false), token);
        });
        await using (var client = new CliDeviceInspector()) await Assert.ThrowsAsync<CliDeviceUnavailableException>(() => client.InspectAsync(fixture.Settings, "fixture-peer", CancellationToken.None));
        Assert.Single(fixture.Received, envelope => envelope.Type == ConnectionMessageTypes.GetTree);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("excessive")]
    [InlineData("wrong-source")]
    [InlineData("binary")]
    [InlineData("oversize")]
    public async Task Invalid_topology_or_frame_content_is_refused_before_a_result(string kind)
    {
        await using var fixture = await DeviceRelayFixture.Start(async (relay, socket, client, token) =>
        {
            var request = (await relay.Read(socket, token))!;
            if (kind is "binary" or "oversize")
            {
                // Valid, unrelated JSON followed by a valid result: without the
                // frame-type/size guard the inspection would incorrectly pass.
                var ignored = ConnectionMessageSerializer.CreateEnvelope("fixture-no-op", "fixture-other",
                    new { padding = kind == "oversize" ? new string('x', 8 * 1024 * 1024) : "valid JSON in a binary frame" }, client);
                await socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(ConnectionMessageSerializer.Serialize(ignored))),
                    kind == "binary" ? WebSocketMessageType.Binary : WebSocketMessageType.Text, true, token);
                await DeviceRelayFixture.Send(socket, DeviceRelayFixture.Tree(client, request), token); return;
            }
            var envelope = DeviceRelayFixture.Topology(client);
            var body = ConnectionMessageSerializer.DeserializeBody<TopologySnapshotBody>(envelope)!;
            if (kind == "duplicate") body.Devices.Add(DeviceRelayFixture.Device("fixture-peer"));
            if (kind == "excessive") body.Devices.AddRange(Enumerable.Range(0, 130).Select(index => DeviceRelayFixture.Device("extra-" + index)));
            envelope = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.TopologySnapshot, kind == "wrong-source" ? "fixture-other" : DeviceRelayFixture.RelayId, body);
            await DeviceRelayFixture.Send(socket, envelope, token);
        });
        await using var client = new CliDeviceInspector();
        await Assert.ThrowsAsync<InvalidDataException>(() => client.InspectAsync(fixture.Settings, "fixture-peer", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData("missing-snapshot")]
    [InlineData("missing-projects")]
    [InlineData("missing-threads")]
    [InlineData("missing-revision")]
    [InlineData("negative-revision")]
    [InlineData("empty-session")]
    [InlineData("duplicate-project")]
    [InlineData("duplicate-thread")]
    public async Task Correlated_tree_replies_must_be_complete_bounded_and_unambiguous(string kind)
    {
        await using var fixture = await DeviceRelayFixture.Start(async (relay, socket, client, token) =>
        {
            var request = (await relay.Read(socket, token))!;
            var body = System.Text.Json.Nodes.JsonNode.Parse(DeviceRelayFixture.Tree(client, request).Body.GetRawText())!.AsObject();
            switch (kind)
            {
                case "missing-snapshot": body.Remove("snapshot"); break;
                case "missing-projects": body["snapshot"]!.AsObject().Remove("projects"); break;
                case "missing-threads": body["snapshot"]!.AsObject().Remove("threads"); break;
                case "missing-revision": body.Remove("revision"); break;
                case "negative-revision": body["revision"] = -1; break;
                case "empty-session": body["sessionId"] = ""; break;
                case "duplicate-project": body["snapshot"]!["projects"]!.AsArray().Add(body["snapshot"]!["projects"]![0]!.DeepClone()); break;
                case "duplicate-thread": body["snapshot"]!["threads"]!.AsArray().Add(body["snapshot"]!["threads"]![0]!.DeepClone()); break;
            }
            await DeviceRelayFixture.Send(socket, ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.TreeResponse, "fixture-peer", body, client, request.Id), token);
        });
        await using var client = new CliDeviceInspector();
        await Assert.ThrowsAsync<InvalidDataException>(() => client.InspectAsync(fixture.Settings, "fixture-peer", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
