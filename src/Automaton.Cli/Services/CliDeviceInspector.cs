using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed class CliDeviceUnavailableException(string message) : IOException(message);
internal sealed record CliDeviceInspection(string MasterDeviceId, IReadOnlyList<ConnectedDeviceInfo> Devices, string? TargetDeviceId, int? Projects, int? Chats);

/// <summary>Short-lived, non-serving protocol client. No hosted sessions, tools, model or tree polling.</summary>
internal sealed class CliDeviceInspector : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly string _identity = "cli-inspect-" + Guid.NewGuid().ToString("N");
    private readonly CliTopologyPolicy _topology = new();
    private long _bytes; private int _receives, _messages;
    private string? _master;
    private const int FrameBytes = 8 * 1024 * 1024;

    internal async Task<CliDeviceInspection> InspectAsync(CliDeviceConnection settings, string? target, CancellationToken token)
    {
        if (settings.Mode == ConnectionMode.None || settings.Endpoint == null)
            throw new CliDeviceUnavailableException("Remote devices are disabled. Configure a running relay in CLI Settings.");
        if (string.IsNullOrWhiteSpace(settings.SharedKey)) throw new ArgumentException("Configure the relay pairing key in CLI Settings before connecting.");
        _socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
            CliRelayCertificatePolicy.Validate(certificate, errors, settings.Pin, DateTimeOffset.UtcNow);
        await _socket.ConnectAsync(settings.Endpoint, token).ConfigureAwait(false);
        var hello = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.RegisterHello, _identity,
            new RegisterHelloBody { DeviceName = "Automaton CLI inspection", Platform = "cli", Role = "slave", Capabilities = [], AppVersion = typeof(CliDeviceInspector).Assembly.GetName().Version?.ToString() ?? "1.0" });
        await SendAsync(hello, token);
        var challengeEnvelope = await ReceiveAsync(token);
        var challenge = challengeEnvelope.Type == ConnectionMessageTypes.AuthChallenge ? ConnectionMessageSerializer.DeserializeBody<AuthChallengeBody>(challengeEnvelope) : null;
        if (challenge == null || !Identity(challengeEnvelope.SourceDeviceId) || !Identity(challenge.Nonce, 4096) ||
            !string.Equals(challenge.Algorithm, "HMACSHA256", StringComparison.OrdinalIgnoreCase) ||
            challengeEnvelope.ReplyTo != null && challengeEnvelope.ReplyTo != hello.Id)
            throw new CliDeviceUnavailableException("The relay did not provide a supported authentication challenge.");
        _master = challengeEnvelope.SourceDeviceId;
        var timestamp = DateTime.UtcNow;
        var auth = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.AuthResponse, _identity,
            new AuthResponseBody { TimestampUtc = timestamp, Signature = ConnectionAuthService.ComputeSignature(settings.SharedKey, challenge.Nonce, _identity, timestamp) }, _master, challengeEnvelope.Id);
        await SendAsync(auth, token);
        var ack = await ReceiveAsync(token);
        var registered = ack.Type == ConnectionMessageTypes.RegisterAck ? ConnectionMessageSerializer.DeserializeBody<RegisterAckBody>(ack) : null;
        if (registered?.MasterDeviceId != _master || ack.SourceDeviceId != _master || ack.ReplyTo != null && ack.ReplyTo != auth.Id)
            throw new CliDeviceUnavailableException("Relay registration was refused. Check the pairing key and endpoint trust.");

        TopologySnapshotBody? snapshot = null; ConnectionEnvelope? request = null;
        while (true)
        {
            var envelope = await ReceiveAsync(token);
            if (envelope.Type == ConnectionMessageTypes.Ping && envelope.SourceDeviceId == _master)
            {
                await SendAsync(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.Pong, _identity, new { ok = true }, _master, envelope.Id), token);
                continue;
            }
            if (envelope.Type == ConnectionMessageTypes.TopologySnapshot)
            {
                if (!_topology.TryValidate(envelope, _master, out _)) throw new InvalidDataException("The relay topology was refused by CLI admission limits.");
                var candidate = ConnectionMessageSerializer.DeserializeBody<TopologySnapshotBody>(envelope)!;
                // A unique, newly registered identity must occur in a fresh snapshot.
                if (!candidate.Devices.Any(device => device.DeviceId == _identity)) continue;
                snapshot = candidate;
                if (target == null) return Result(snapshot, null, null);
                if (!snapshot.Devices.Any(device => device.DeviceId == target && device.Status?.ToLowerInvariant() is "online" or "connected"))
                    throw new CliDeviceUnavailableException("The exact selected device is not advertised online; no peer request was sent.");
                if (request != null) continue;
                request = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.GetTree, _identity, new GetTreeBody(), target);
                await SendAsync(request, token);
                continue;
            }
            if (request != null && envelope.Type == ConnectionMessageTypes.TreeResponse && envelope.SourceDeviceId == target && envelope.ReplyTo == request.Id)
            {
                // Required wire fields must exist; DTO initializers otherwise turn
                // a missing snapshot/list into a seemingly valid empty tree.
                var rawSnapshot = Field(envelope.Body, "snapshot");
                var rawProjects = Field(rawSnapshot, "projects"); var rawThreads = Field(rawSnapshot, "threads");
                if (Field(envelope.Body, "revision").ValueKind != JsonValueKind.Number || rawSnapshot.ValueKind != JsonValueKind.Object ||
                    rawProjects.ValueKind != JsonValueKind.Array || rawThreads.ValueKind != JsonValueKind.Array ||
                    rawProjects.GetArrayLength() > 4096 || rawThreads.GetArrayLength() > 32768)
                    throw new InvalidDataException("The selected device returned an incomplete or excessive tree.");
                var tree = ConnectionMessageSerializer.DeserializeBody<TreeResponseBody>(envelope);
                if (tree == null || tree.IsEmpty || !Identity(tree.SessionId) || tree.Revision < 0 || tree.Snapshot?.Projects == null || tree.Snapshot.Threads == null ||
                    tree.Snapshot.Projects.Count > 4096 || tree.Snapshot.Threads.Count > 32768 ||
                    tree.Snapshot.Projects.Any(project => project == null || !Identity(project.Id, 2048)) ||
                    tree.Snapshot.Threads.Any(thread => thread == null || !Identity(thread.Id, 2048)))
                    throw new InvalidDataException("The selected device returned an incomplete or excessive tree.");
                if (tree.Snapshot.Projects.Select(project => project.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != tree.Snapshot.Projects.Count ||
                    tree.Snapshot.Threads.Select(thread => thread.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != tree.Snapshot.Threads.Count)
                    throw new InvalidDataException("The selected device returned duplicate tree identities.");
                return Result(snapshot!, tree.Snapshot.Projects.Count, tree.Snapshot.Threads.Count);
            }
            if (envelope.Type == ConnectionMessageTypes.Error && (envelope.SourceDeviceId == _master || envelope.SourceDeviceId == target) &&
                (request == null || envelope.ReplyTo == request.Id))
                throw new CliDeviceUnavailableException("Relay or peer inspection was refused; remote error payload omitted.");
            // Deliberately ignore all inbound commands, sessions, tool calls and unrelated replies.
        }

        CliDeviceInspection Result(TopologySnapshotBody body, int? projects, int? chats) => new(body.MasterDeviceId,
            body.Devices.Where(device => device.DeviceId != _identity && (target == null || device.DeviceId == target)).ToArray(), target, projects, chats);
    }

    internal static bool Identity(string? value, int maximum = 128) => !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && value == value.Trim() && !value.Any(char.IsControl);

    private static JsonElement Field(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject()) if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return default;
    }

    private Task SendAsync(ConnectionEnvelope envelope, CancellationToken token) => _socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(ConnectionMessageSerializer.Serialize(envelope))), WebSocketMessageType.Text, true, token);

    private async Task<ConnectionEnvelope> ReceiveAsync(CancellationToken token)
    {
        if (++_messages > 1024) throw new InvalidDataException("Device inspection exceeded its message allowance.");
        using var bytes = new MemoryStream(); var buffer = new byte[16384];
        while (true)
        {
            if (++_receives > 4096) throw new InvalidDataException("Device inspection exceeded its receive allowance.");
            var part = await _socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close) throw new CliDeviceUnavailableException("The relay disconnected before inspection completed.");
            if (part.MessageType != WebSocketMessageType.Text || bytes.Length + part.Count > FrameBytes || (_bytes += part.Count) > 32L * 1024 * 1024)
                throw new InvalidDataException("Device inspection exceeded its text-frame allowance.");
            bytes.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) break;
        }
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
            using var json = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 }); Check(json.RootElement);
            var envelope = ConnectionMessageSerializer.DeserializeEnvelope(text) ?? throw new InvalidDataException("Missing connection envelope.");
            if (envelope.Version != 1 || !Identity(envelope.Id) || !Identity(envelope.SourceDeviceId) ||
                envelope.TargetDeviceId != null && envelope.TargetDeviceId != _identity)
                throw new InvalidDataException("Invalid or misaddressed connection envelope.");
            return envelope;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        { throw new InvalidDataException("Invalid inspection envelope; remote payload omitted."); }
    }

    private static void Check(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject()) { if (!names.Add(property.Name)) throw new InvalidDataException("Ambiguous inspection envelope."); Check(property.Value); }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) Check(item);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Inspection complete", grace.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
        finally { _socket.Abort(); _socket.Dispose(); }
    }
}
