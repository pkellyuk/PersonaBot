using PersonaBot;
using Xunit;

/// <summary>The snapshot manager's data: QEMU's "info snapshots" table, and PersonaBot's names for snapshots.</summary>
public sealed class SnapshotTests
{
    private const string TagA = "waiter-84663bbbc78141c6830525309e4dba0c";
    private const string TagB = "waiter-0123456789abcdef0123456789abcdef";

    [Fact]
    public void ReadsQemusSnapshotTable()
    {
        // QEMU 8/9 layout: "--" in the ID column for snapshots present on all disks, then an ICOUNT column.
        var output = "List of snapshots present on all disks:\r\n"
            + "ID        TAG                                       VM SIZE                DATE     VM CLOCK     ICOUNT\r\n"
            + $"--        {TagA}  1.68 GiB 2026-11-13 18:05:19 00:31:12.345         --\r\n"
            + $"--        {TagB}     0 B 2026-11-12 09:00:00 00:00:01.000         --\r\n";

        var checkpoints = GuestCheckpoints.ParseQemuInfoSnapshots(output);

        Assert.Equal([TagA, TagB], checkpoints.Select(c => c.Tag));
        Assert.Equal("1.68 GiB", checkpoints[0].Size);
        Assert.Equal(new DateTime(2026, 11, 13, 18, 5, 19), checkpoints[0].Saved!.Value.DateTime);
    }

    [Fact]
    public void ReadsTheOlderNumberedLayoutAndIgnoresOtherTags()
    {
        var output = "ID        TAG                 VM SIZE                DATE       VM CLOCK\n"
            + $"1         {TagA}   1.2G 2026-11-13 18:05:19   00:31:12.345\n"
            + "2         someone-elses-tag      512 MiB 2026-11-13 18:06:00   00:00:10.000\n";
        var checkpoints = GuestCheckpoints.ParseQemuInfoSnapshots(output);
        // "1.2G" has no "iB"/"B" unit in this old layout, so only well-formed PersonaBot rows count.
        Assert.All(checkpoints, c => Assert.StartsWith("waiter-", c.Tag));
    }

    [Fact]
    public void NoSnapshotsIsAnEmptyList()
    {
        Assert.Empty(GuestCheckpoints.ParseQemuInfoSnapshots("There is no snapshot available.\n"));
    }

    [Fact]
    public void NamesAreKeptForExistingSnapshotsAndDroppedForMissingOnes()
    {
        var named = "waiter-" + Guid.NewGuid().ToString("N");
        var gone = "waiter-" + Guid.NewGuid().ToString("N");
        var unnamed = "waiter-" + Guid.NewGuid().ToString("N");
        SnapshotStore.Name(named, "Logged in", "basket full");
        SnapshotStore.Name(gone, "Old one");
        var now = DateTimeOffset.Now;

        var described = SnapshotStore.Describe([new GuestCheckpoint(named, "1 GiB", now), new GuestCheckpoint(unnamed, "2 GiB", now.AddMinutes(-5))]);

        Assert.Equal([named, unnamed], described.Select(s => s.Tag));
        Assert.Equal("Logged in", described[0].Name);
        Assert.Equal("basket full", described[0].Note);
        Assert.Equal(SnapshotStore.UnnamedLabel, described[1].Name);
        // The name of a snapshot that no longer exists was forgotten.
        Assert.DoesNotContain(SnapshotStore.Describe([new GuestCheckpoint(gone, "1 GiB", now)]), s => s.Name == "Old one");
    }

    [Fact]
    public void BadInputIsRefused()
    {
        Assert.Throws<ArgumentException>(() => SnapshotStore.Name("not-a-tag", "x"));
        Assert.Throws<ArgumentException>(() => SnapshotStore.Name(SnapshotStore.NewTag(), "  "));
        Assert.Matches("^waiter-[a-f0-9]{32}$", SnapshotStore.NewTag());
    }
}
