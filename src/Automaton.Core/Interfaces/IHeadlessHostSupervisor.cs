namespace Automaton.Core.Interfaces;

/// <summary>
/// A headless host this app spawned, and therefore may kill.
/// </summary>
public sealed class HeadlessHostHandle
{
    public required string DeviceId { get; init; }

    public required string DeviceName { get; init; }

    public required int ProcessId { get; init; }

    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Spawns and kills headless conversation hosts.
///
/// Only a head that can start processes implements this. It is resolved as an optional
/// dependency so heads that cannot - the Android app - get null, and the UI that depends on
/// it stays hidden rather than needing to know which platform it is on. See XPSEP.md.
///
/// The distinction that matters is ownership: a host we spawned has a process id we hold,
/// so killing it is a real kill that needs nothing to cooperate. Devices we did not spawn
/// can never be killed from here, only forgotten.
/// </summary>
public interface IHeadlessHostSupervisor
{
    /// <summary>Hosts currently believed to be running.</summary>
    IReadOnlyList<HeadlessHostHandle> Hosts { get; }

    /// <summary>True when this device id belongs to a host we spawned and can kill.</summary>
    bool IsSupervised(string deviceId);

    /// <summary>
    /// Starts a host and waits for it to register in the device topology, so the caller can
    /// route a conversation at it immediately. Returns null when it fails to appear.
    /// </summary>
    /// <param name="parentDeviceName">This device's name; the host is named after it.</param>
    Task<HeadlessHostHandle?> SpawnAsync(string parentDeviceName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Kills a host we spawned, with its whole process tree. Returns false when the device
    /// is not one of ours. This is the hard stop: no cancellation token is consulted and
    /// nothing in the host gets a chance to refuse.
    /// </summary>
    bool Kill(string deviceId);

    /// <summary>Kills every host we spawned, e.g. on shutdown.</summary>
    void KillAll();
}
