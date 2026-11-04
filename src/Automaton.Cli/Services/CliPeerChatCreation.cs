using System.Text.Json;
using System.Threading.Channels;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed record CliRemoteProjectTarget(string DeviceId, string DeviceName, string ProjectId, string ProjectName);
internal sealed record CliRemoteCreatedChat(CliRemoteProjectTarget Target, string AdvertisedId, string Name, string WorkingDirectory);

internal interface ICliPeerChatCreationTransport : ICliPeerTreeTransport
{
    Task<RemoteCommandResult> CreateAsync(string deviceId, string deviceName, string projectId, CancellationToken token);
}

/// <summary>Uses the desktop's existing thread-new command, once, then confirms ownership in a newer peer tree.</summary>
internal sealed class CliPeerChatCreation(ICliPeerChatCreationTransport transport, TimeSpan? timeout = null, TimeSpan? pollInterval = null)
{
    private readonly TimeSpan _timeout = Interval(timeout ?? TimeSpan.FromSeconds(20));
    private readonly TimeSpan _poll = Interval(pollInterval ?? TimeSpan.FromSeconds(1));
    private int _busy;

    internal async Task<CliRemoteCreatedChat> CreateAsync(CliRemoteProjectTarget target, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(target.DeviceId) || target.DeviceId.Length > 128 || target.DeviceId == transport.LocalDeviceId ||
            !Guid.TryParseExact(target.ProjectId, "D", out _))
            throw new ArgumentException("Select an exact remote device and registered project identity.");
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) throw new InvalidOperationException("Another remote chat creation is still pending.");
        var received = Channel.CreateBounded<TreeResponseEnvelope>(new BoundedChannelOptions(1)
            { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });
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
            var project = before.Snapshot.Projects.SingleOrDefault(item => item.Id == target.ProjectId)
                ?? throw new InvalidOperationException("This project is no longer registered on the selected peer. Refresh its tree.");
            if (!ValidText(project.Path, 32768)) throw new InvalidDataException("The selected peer project has no valid working folder.");
            EnsureOnline(); bound.Token.ThrowIfCancellationRequested();
            while (received.Reader.TryRead(out _)) { }
            sent = true; // Even a transport exception can mean delivery happened. Never replay creation.
            var reply = await transport.CreateAsync(target.DeviceId, target.DeviceName, target.ProjectId, bound.Token)
                .WaitAsync(bound.Token).ConfigureAwait(false);
            var descriptor = Parse(reply, target.ProjectId, project.Path);
            if (before.Snapshot.Threads.Any(item => NativeId(item) == descriptor.Id))
                throw new InvalidDataException("The peer returned an existing chat identity for a new chat.");
            var after = await ReadTreeAsync(before.SessionId, before.Revision, descriptor.Id).ConfigureAwait(false);
            var matches = after.Snapshot.Threads.Where(item => NativeId(item) == descriptor.Id).ToArray();
            if (matches.Length != 1 || matches[0].ProjectId != target.ProjectId || matches[0].Name != descriptor.Name ||
                matches[0].AutomationEnabled || matches[0].ProjectPath != project.Path ||
                after.Snapshot.Projects.Single(item => item.Id == target.ProjectId).Path != project.Path)
                throw new InvalidDataException("The new chat's project, folder or identity could not be confirmed.");
            return new(target with { ProjectName = project.Name }, matches[0].Id, matches[0].Name, project.Path);
        }
        catch (Exception ex) when (sent)
        {
            throw new CliPeerActionUncertainException("Remote chat creation was sent, but its outcome was not confirmed. A chat may have been created; refresh that device before retrying.", ex);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && bound.IsCancellationRequested)
        { throw new TimeoutException("The selected peer did not return a fresh tree. No chat creation was sent."); }
        finally
        {
            transport.TreeReceived -= Observe; received.Writer.TryComplete(); Volatile.Write(ref _busy, 0);
        }

        void EnsureOnline()
        {
            if (!transport.IsOnline(target.DeviceId)) throw new IOException("The selected peer is offline or no longer advertised.");
        }

        async Task<TreeResponseEnvelope> ReadTreeAsync(string? session, long revision, Guid? created)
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
                    ValidateTree(response);
                    if (session != null && response.SessionId != session) throw new IOException("The selected peer restarted while creating the chat.");
                    if (created == null || response.Revision > revision && response.Snapshot.Threads.Any(item => NativeId(item) == created)) return response;
                }
                await Task.Delay(_poll, bound.Token).ConfigureAwait(false);
            }
        }
    }

    private static (Guid Id, string Name) Parse(RemoteCommandResult reply, string projectId, string path)
    {
        if (!reply.Success || string.IsNullOrEmpty(reply.Output) || reply.Output.Length > 65536)
            throw new InvalidDataException("The peer did not return a valid new-chat descriptor.");
        using var document = JsonDocument.Parse(reply.Output, new JsonDocumentOptions { MaxDepth = 8 });
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid new-chat descriptor.");
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in document.RootElement.EnumerateObject())
            if (!values.TryAdd(property.Name, property.Value)) throw new InvalidDataException("Ambiguous new-chat descriptor.");
        string? Text(string key) => values.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var name = Text("Name");
        if (!Guid.TryParseExact(Text("Id"), "D", out var id) || id == Guid.Empty || Text("ProjectId") != projectId ||
            Text("ProjectPath") != path || !ValidText(name, 4096) ||
            !values.TryGetValue("AutomationEnabled", out var automation) || automation.ValueKind != JsonValueKind.False)
            throw new InvalidDataException("The peer returned an invalid new-chat identity, project, folder or automation setting.");
        return (id, name!);
    }

    private static Guid? NativeId(RemoteTreeThreadItem item)
    {
        try { return Guid.Parse(CliPeerChatRename.NativeThreadId(new("", "", item.ProjectId, item.Id, item.Name))); }
        catch (ArgumentException) { return null; }
        catch (FormatException) { return null; }
    }

    private static bool ValidText(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);

    private static void ValidateTree(TreeResponseEnvelope response)
    {
        var tree = response.Snapshot;
        if (!ValidText(response.SessionId, 128) || response.Revision < 0 || tree?.Projects == null || tree.Threads == null ||
            tree.Projects.Count > 4096 || tree.Threads.Count > 32768 ||
            tree.Projects.Any(p => p == null || !ValidText(p.Id, 128) || p.ThreadCount < 0 || p.Name == null || p.Name.Length > 4096 || p.Path == null || p.Path.Length > 32768) ||
            tree.Threads.Any(t => t == null || !ValidText(t.Id, 4096) || !ValidText(t.ProjectId, 128) || t.Name == null || t.Name.Length > 4096 || t.ProjectPath == null || t.ProjectPath.Length > 32768) ||
            tree.Projects.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != tree.Projects.Count ||
            tree.Threads.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() != tree.Threads.Count)
            throw new InvalidDataException("The peer returned an invalid or oversized project tree.");
        long characters = tree.Projects.Sum(p => (long)p.Id.Length + p.Name.Length + p.Path.Length) +
            tree.Threads.Sum(t => (long)t.Id.Length + t.ProjectId.Length + t.Name.Length + t.ProjectPath.Length);
        var projects = tree.Projects.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var counts = tree.Threads.GroupBy(t => t.ProjectId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        if (characters > 8 * 1024 * 1024 || counts.Keys.Any(id => !projects.ContainsKey(id)) ||
            tree.Projects.Any(p => counts.GetValueOrDefault(p.Id) != p.ThreadCount))
            throw new InvalidDataException("The peer returned an incomplete or oversized project tree.");
    }

    private static TimeSpan Interval(TimeSpan value) => value > TimeSpan.Zero && value <= TimeSpan.FromMinutes(2)
        ? value : throw new ArgumentOutOfRangeException(nameof(value));
}
