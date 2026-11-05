using System.Threading.Channels;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed record CliRemoteThreadTarget(string DeviceId, string DeviceName, string ProjectId, string AdvertisedId, string Name);
internal sealed record CliRemoteRenameResult(string Name, bool Changed);
internal sealed class CliPeerActionUncertainException(string message, Exception inner) : IOException(message, inner);

internal interface ICliPeerTreeTransport
{
    event EventHandler<TreeResponseEnvelope>? TreeReceived;
    string LocalDeviceId { get; }
    bool IsOnline(string deviceId);
    void RequestFullTree(string deviceId);
    void Rename(string deviceId, string projectId, string threadId, string name);
}

internal sealed class CliPeerTreeTransport(RemoteSessionService sessions, DeviceTopologyService topology) : ICliPeerChatCreationTransport
{
    public event EventHandler<TreeResponseEnvelope>? TreeReceived
    { add => sessions.TreeResponseReceived += value; remove => sessions.TreeResponseReceived -= value; }
    public string LocalDeviceId => sessions.LocalDeviceId;
    public bool IsOnline(string deviceId) => topology.Devices.Any(device => device.DeviceId == deviceId && device.Status?.ToLowerInvariant() is "online" or "connected");
    public void RequestFullTree(string deviceId) => sessions.SendGetTreeRequest(deviceId, 0);
    public void Rename(string deviceId, string projectId, string threadId, string name) => sessions.SendThreadRename(projectId, threadId, name, deviceId);
    public Task<RemoteCommandResult> CreateAsync(string deviceId, string deviceName, string projectId, CancellationToken token)
        => sessions.QueryAsync(deviceId, deviceName, $"thread new {projectId} --json", recordInSession: false, cancellationToken: token);
}

/// <summary>Legacy rename has no acknowledgement. Confirm the desired state from a newer full tree, with no mutation retry.</summary>
internal sealed class CliPeerChatRename(ICliPeerTreeTransport transport, TimeSpan? timeout = null, TimeSpan? pollInterval = null)
{
    private readonly TimeSpan _timeout = Interval(timeout ?? TimeSpan.FromSeconds(20));
    private readonly TimeSpan _poll = Interval(pollInterval ?? TimeSpan.FromSeconds(1));
    private int _busy;

    internal async Task<CliRemoteRenameResult> RenameAsync(CliRemoteThreadTarget target, string name, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(name);
        name = name.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.Any(char.IsControl)) throw new ArgumentException("Use a remote chat name of 1–200 characters without control characters.");
        var threadId = NativeThreadId(target);
        if (string.IsNullOrWhiteSpace(target.DeviceId) || target.DeviceId.Length > 128 || target.DeviceId == transport.LocalDeviceId)
            throw new ArgumentException("Select an exact remote device identity.");
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) throw new InvalidOperationException("Another remote rename is still pending.");
        var received = Channel.CreateBounded<TreeResponseEnvelope>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(token); bound.CancelAfter(_timeout);
        var sent = false;
        void Observe(object? sender, TreeResponseEnvelope response)
        {
            if (response.SourceDeviceId == target.DeviceId && !response.IsEmpty) received.Writer.TryWrite(response);
        }
        transport.TreeReceived += Observe;
        try
        {
            var before = await ReadTreeAsync(null, 0, null).ConfigureAwait(false);
            var source = Match(before, target);
            if (source == null) throw new InvalidOperationException("This remote chat is no longer in the selected project. Refresh the tree.");
            if (source.Name == name) return new(name, false);
            EnsureOnline(); bound.Token.ThrowIfCancellationRequested();
            while (received.Reader.TryRead(out _)) { }
            sent = true; // A transport exception can leave delivery uncertain too.
            transport.Rename(target.DeviceId, target.ProjectId, threadId, name);
            await ReadTreeAsync(before.SessionId, before.Revision, name).ConfigureAwait(false);
            return new(name, true);
        }
        catch (Exception ex) when (sent)
        {
            throw new CliPeerActionUncertainException("Remote rename was sent, but its outcome was not confirmed. It may have completed; refresh that device before retrying.", ex);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && bound.IsCancellationRequested)
        { throw new TimeoutException("The selected peer did not return a fresh tree. No rename was sent."); }
        finally
        {
            transport.TreeReceived -= Observe; received.Writer.TryComplete(); Volatile.Write(ref _busy, 0);
        }

        void EnsureOnline()
        {
            if (!transport.IsOnline(target.DeviceId)) throw new IOException("The selected peer is offline or no longer advertised.");
        }

        async Task<TreeResponseEnvelope> ReadTreeAsync(string? sessionId, long revision, string? desiredName)
        {
            while (true)
            {
                EnsureOnline(); bound.Token.ThrowIfCancellationRequested(); transport.RequestFullTree(target.DeviceId);
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(bound.Token); tick.CancelAfter(_poll);
                TreeResponseEnvelope? response = null;
                try { response = await received.Reader.ReadAsync(tick.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!bound.IsCancellationRequested && tick.IsCancellationRequested) { }
                if (response != null)
                {
                    if (string.IsNullOrWhiteSpace(response.SessionId) || response.SessionId.Length > 128 || response.Revision < 0 ||
                        response.Snapshot?.Projects == null || response.Snapshot.Threads == null || response.Snapshot.Projects.Count > 10000 || response.Snapshot.Threads.Count > 50000)
                        throw new InvalidDataException("The peer tree lacks a valid session, revision or bounded snapshot.");
                    if (sessionId != null && response.SessionId != sessionId) throw new IOException("The selected peer restarted while confirming the rename.");
                    if (response.Snapshot.Threads.Any(thread => thread == null || string.IsNullOrWhiteSpace(thread.Id) || thread.Id.Length > 4096 ||
                        string.IsNullOrWhiteSpace(thread.ProjectId) || thread.ProjectId.Length > 128)) throw new InvalidDataException("The peer tree contains invalid chat identities.");
                    if (response.Snapshot.Projects.Any(project => project == null || string.IsNullOrWhiteSpace(project.Id) || project.Id.Length > 128 || project.ThreadCount < 0) ||
                        response.Snapshot.Projects.Select(project => project.Id).Distinct(StringComparer.Ordinal).Count() != response.Snapshot.Projects.Count ||
                        response.Snapshot.Threads.Select(thread => thread.Id).Distinct(StringComparer.Ordinal).Count() != response.Snapshot.Threads.Count)
                        throw new InvalidDataException("The peer tree contains invalid or duplicate identities.");
                    var counts = response.Snapshot.Threads.GroupBy(thread => thread.ProjectId, StringComparer.Ordinal)
                        .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
                    var complete = response.Snapshot.Projects.Any(project => project.Id == target.ProjectId) && response.Snapshot.Projects.All(project =>
                        counts.GetValueOrDefault(project.Id) >= project.ThreadCount);
                    if (complete && (desiredName == null || response.Revision > revision && Match(response, target)?.Name == desiredName))
                        return response;
                }
                await Task.Delay(_poll, bound.Token).ConfigureAwait(false);
            }
        }
    }

    private static TimeSpan Interval(TimeSpan value) => value > TimeSpan.Zero && value <= TimeSpan.FromMinutes(2)
        ? value : throw new ArgumentOutOfRangeException(nameof(value), "Use a positive peer-control interval of at most two minutes.");

    private static RemoteTreeThreadItem? Match(TreeResponseEnvelope response, CliRemoteThreadTarget target)
    {
        var matches = response.Snapshot.Threads.Where(thread => thread != null && thread.Id == target.AdvertisedId && thread.ProjectId == target.ProjectId).Take(2).ToArray();
        if (matches.Length > 1) throw new InvalidDataException("The peer tree contains duplicate chat identities.");
        return matches.SingleOrDefault();
    }

    internal static string NativeThreadId(CliRemoteThreadTarget target)
    {
        if (!Guid.TryParse(target.ProjectId, out var project)) throw new ArgumentException("Remote rename requires an advertised project identity.");
        if (Guid.TryParse(target.AdvertisedId, out _)) return target.AdvertisedId;
        var parts = target.AdvertisedId.Replace('\\', '/').Split('/');
        if (parts.Length == 3 && parts[0] == "projects" && Guid.TryParse(parts[1], out var owner) && owner == project &&
            parts[2].EndsWith(".json", StringComparison.Ordinal) && Guid.TryParse(parts[2][..^5], out _)) return parts[2][..^5];
        throw new ArgumentException("The peer does not advertise a native thread identity for this chat. Refresh or update the peer.");
    }
}
