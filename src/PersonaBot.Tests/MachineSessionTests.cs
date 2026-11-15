using PersonaBot;
using Xunit;

[Collection(SessionCollection.Name)]
public sealed class MachineSessionTests
{
    [Fact]
    public void ConcurrentMachinesKeepChatsDraftsQueuesAndCheckpointsSeparate()
    {
        var machineA = "tab-a-" + Guid.NewGuid().ToString("N");
        var machineB = "tab-b-" + Guid.NewGuid().ToString("N");
        var persona = DefaultPersonas.All[1];
        MachineSessions.PreserveLegacyChatsFor("legacy-owner");
        var a = new ChatStore(MachineSessions.ProjectId(machineA, persona));
        var b = new ChatStore(MachineSessions.ProjectId(machineB, persona));
        Assert.NotEqual(a.ProjectId, b.ProjectId);
        Assert.NotEqual(a.ActiveId, b.ActiveId);
        var tag = "waiter-" + Guid.NewGuid().ToString("N");
        SessionStore.SaveFor(a, new SessionState { Draft = "A draft", CpuCount = 2, MemoryMb = 2048, SnapshotTag = tag,
            Queue = [new QueuedMessage("a", "A next", null, DateTimeOffset.UtcNow)] });
        SessionStore.SaveFor(b, new SessionState { Draft = "B draft", CpuCount = 4, MemoryMb = 4096 });
        Assert.Equal("A draft", SessionStore.LoadFor(a)!.Draft);
        Assert.Equal("A next", SessionStore.LoadFor(a)!.Queue.Single().Text);
        Assert.Equal(tag, SessionStore.LoadFor(a)!.SnapshotTag);
        Assert.Equal("B draft", SessionStore.LoadFor(b)!.Draft);
        Assert.Null(SessionStore.LoadFor(b)!.SnapshotTag);
        Assert.Empty(SessionStore.LoadFor(b)!.Queue);
        Assert.Equal(a.ProjectId, new ChatStore(MachineSessions.ProjectId(machineA, persona)).ProjectId);
        Assert.NotEqual(a.ProjectId, MachineSessions.ProjectId(machineA, DefaultPersonas.All[2]));
    }

    [Fact]
    public void PersonaSelectionIsIndependentOfOtherTabsAndTheLegacySelection()
    {
        var original = new PersonaStore().ActiveId;
        var a = new PersonaStore("tab-a-" + Guid.NewGuid().ToString("N"));
        var b = new PersonaStore("tab-b-" + Guid.NewGuid().ToString("N"));
        a.Activate(DefaultPersonas.All[1].Id);
        b.Activate(DefaultPersonas.All[2].Id);
        Assert.Equal(DefaultPersonas.All[1].Id, a.ActiveId);
        Assert.Equal(DefaultPersonas.All[2].Id, b.ActiveId);
        Assert.Equal(original, new PersonaStore().ActiveId);
    }

    [Fact]
    public void OneFolderCannotBeOpenedTwiceButDifferentMachinesCanRunTogether()
    {
        var root = Path.Combine(TestDataFolder.Root, "leases", Guid.NewGuid().ToString("N"));
        var first = MachineLease.Acquire(Path.Combine(root, "a"));
        using var second = MachineLease.Acquire(Path.Combine(root, "b"));
        Assert.Throws<IOException>(() => MachineLease.Acquire(Path.Combine(root, "a")));
        first.Dispose();
        using var reopened = MachineLease.Acquire(Path.Combine(root, "a"));
    }
}
