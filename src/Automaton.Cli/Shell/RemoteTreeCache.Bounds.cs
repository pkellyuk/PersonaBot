using Automaton.Core.Models;

namespace Automaton.Cli.Shell;

internal sealed record RemoteTreeCacheLimits(int Peers = 128, int Projects = 4096, int Threads = 32768,
    long PeerBytes = 16L * 1024 * 1024, long Bytes = 64L * 1024 * 1024);
internal sealed record RemoteTreeView(IReadOnlyList<RemoteProjectInfo> Projects, IReadOnlyList<RemoteThreadInfo> Threads, string? Notice);

internal sealed partial class RemoteTreeCache
{
    // Account repeated strings conservatively, even when the wire object shares
    // their instances. Fixed charges cover records/list slots/state and notices;
    // these are cache-accounting budgets, not a process working-set measurement.
    private const long StateBytes = 2048;
    internal (int Peers, long Bytes) Retained { get { lock (_lock) return (_byDevice.Count, _bytes); } }
    internal RemoteTreeView GetView(string deviceId)
    {
        lock (_lock) return _byDevice.TryGetValue(deviceId, out var state)
            ? new(state.Projects.ToArray(), state.Threads.ToArray(), state.Notice)
            : new([], [], _capacityNotice);
    }
    internal string? GetNotice(string deviceId) { lock (_lock) return _byDevice.TryGetValue(deviceId, out var state) ? state.Notice : _capacityNotice; }
    internal void ApplyUpdateForTest(RemoteConversationUpdatedEnvelope envelope) => OnConversationUpdatedReceived(this, envelope);
    private static bool Identity(string? value, int maximum = 2048) => !string.IsNullOrWhiteSpace(value) && value.Length <= maximum;
    private bool FitsReplacement(DeviceTreeState state, long change) => state.Bytes + change <= _limits.PeerBytes && _bytes + change <= _limits.Bytes;
    private string? Validate(RemoteTreeSnapshot? snapshot, out long bytes)
    {
        bytes = StateBytes;
        if (snapshot?.Projects == null || snapshot.Threads == null) return "Remote tree has missing project/chat lists.";
        if (snapshot.Projects.Count > _limits.Projects || snapshot.Threads.Count > _limits.Threads) return "Remote tree exceeds the project/chat count limit.";
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var threads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in snapshot.Projects)
        {
            if (project == null || !Identity(project.Id) || !projects.Add(project.Id) || project.Name?.Length > 4096 || project.Path?.Length > 32768 || project.ThreadCount < 0) return "Remote tree has invalid or duplicate project metadata.";
            bytes += 96 + Charge(project.Id) + Charge(project.Name) + Charge(project.Path);
            if (bytes > _limits.PeerBytes) return "Remote tree exceeds the per-peer byte limit.";
        }
        foreach (var thread in snapshot.Threads)
        {
            if (thread == null || !Identity(thread.Id) || !threads.Add(thread.Id) || thread.Name?.Length > 4096 || thread.ProjectId?.Length > 2048 || thread.ProjectName?.Length > 4096 || thread.ProjectPath?.Length > 32768 || thread.LastModifiedAt?.Length > 128) return "Remote tree has invalid or duplicate chat metadata.";
            projects.Add(string.IsNullOrWhiteSpace(thread.ProjectId) ? "__unassigned__" : thread.ProjectId);
            if (projects.Count > _limits.Projects) return "Remote tree exceeds the inferred project count limit.";
            bytes += 128 + Charge(thread.Id) + Charge(string.IsNullOrWhiteSpace(thread.Name) ? "Untitled" : thread.Name) + Charge(thread.ProjectId) + Charge(thread.ProjectName) + Charge(thread.ProjectPath) + Charge(thread.LastModifiedAt);
            if (bytes > _limits.PeerBytes) return "Remote tree exceeds the per-peer byte limit.";
        }
        return null;
    }
    private static long Charge(string? text) => 24 + 2L * (text?.Length ?? 0);
}
