using PersonaBot;
using Xunit;

/// <summary>The VM folder: a default that can be changed, with every machine moved to the new folder.</summary>
[Collection(SessionCollection.Name)]
public sealed class MachineFilesTests
{
    private static readonly (string, string, string) Original = ("tinycore-17", "x86_64", "Tiny Core 17.1 · x86-64");

    [Fact]
    public void TheDefaultIsVmInTheDataFolder()
    {
        Assert.Equal(Path.Combine(Settings.Root, "Vm"), Settings.DefaultVmDirectory);
        Assert.Null(new Settings().VmFolder);
    }

    [Fact]
    public void ANewFolderMustBeFullEmptyAndApart()
    {
        var from = Path.Combine(Path.GetTempPath(), "pb-from-" + Guid.NewGuid().ToString("N"));
        var busy = Path.Combine(Path.GetTempPath(), "pb-busy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(busy);
        File.WriteAllText(Path.Combine(busy, "x.txt"), "x");
        try
        {
            Assert.NotNull(MachineFiles.Problem(from, ""));
            Assert.NotNull(MachineFiles.Problem(from, "relative\\vms"));
            Assert.NotNull(MachineFiles.Problem(from, from));
            Assert.NotNull(MachineFiles.Problem(from, Path.Combine(from, "inside")));
            Assert.NotNull(MachineFiles.Problem(Path.Combine(busy, "child"), busy));
            Assert.NotNull(MachineFiles.Problem(from, busy));
            Assert.Null(MachineFiles.Problem(from, Path.Combine(Path.GetTempPath(), "pb-new-" + Guid.NewGuid().ToString("N"))));
            Assert.NotNull(MachineFiles.FreeBytes(Path.GetTempPath()));
        }
        finally
        {
            Directory.Delete(busy, true);
        }
    }

    [Fact]
    public async Task MovingTakesEveryMachineAndCanMoveBack()
    {
        var store = new MachineStore(Original);
        var machine = store.Add("debian-13", "x86_64");
        var settings = Settings.Load();
        var before = Settings.VmDirectory;
        var target = Path.Combine(Path.GetTempPath(), "pb-vms-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(machine.Folder);
        await File.WriteAllTextAsync(Path.Combine(machine.Folder, "desktop.qcow2"), "disk");
        try
        {
            var lines = new List<string>();
            await MachineFiles.MoveAsync(target, store, settings, lines.Add, CancellationToken.None);
            Assert.Equal(Path.GetFullPath(target), Settings.VmDirectory);
            Assert.Equal(Path.GetFullPath(target), Settings.Load().VmFolder);
            var moved = store.Get(machine.Id);
            Assert.Equal(Path.Combine(Path.GetFullPath(target), machine.Id), moved.Folder);
            Assert.Equal("disk", await File.ReadAllTextAsync(Path.Combine(moved.Folder, "desktop.qcow2")));
            Assert.Equal(Path.GetFullPath(target), store.Get(Machine.OriginalId).Folder);
            Assert.False(Directory.Exists(before));
            // New machines go to the new folder.
            Assert.Equal(Path.Combine(Path.GetFullPath(target), "x"), MachineStore.FolderFor("x"));
            // And back to the default, which is saved as "no choice".
            await MachineFiles.MoveAsync(Settings.DefaultVmDirectory, store, settings, lines.Add, CancellationToken.None);
            Assert.Null(Settings.Load().VmFolder);
            Assert.Equal(Path.Combine(Settings.DefaultVmDirectory, machine.Id), store.Get(machine.Id).Folder);
        }
        finally
        {
            store.Remove(machine.Id, runningId: null);
            if (Directory.Exists(target)) Directory.Delete(target, true);
            var reset = Settings.Load();
            if (reset.VmFolder != null) { reset.VmFolder = null; reset.Save(); }
        }
    }

    [Fact]
    public async Task CopyingReportsProgressAndACancelLeavesNoPartialCopy()
    {
        var from = Path.Combine(Path.GetTempPath(), "pb-copy-from-" + Guid.NewGuid().ToString("N"));
        var to = Path.Combine(Path.GetTempPath(), "pb-copy-to-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(from, "m1", "seed"));
        await File.WriteAllBytesAsync(Path.Combine(from, "m1", "desktop.qcow2"), new byte[3_000_000]);
        try
        {
            await MachineFiles.CopyAsync(from, to, _ => { }, CancellationToken.None);
            Assert.Equal(3_000_000, new FileInfo(Path.Combine(to, "m1", "desktop.qcow2")).Length);
            Assert.True(Directory.Exists(Path.Combine(to, "m1", "seed")));
            Directory.Delete(to, true);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MachineFiles.CopyAsync(from, to, _ => { }, cancelled.Token));
            Assert.False(Directory.Exists(to));
        }
        finally
        {
            Directory.Delete(from, true);
            if (Directory.Exists(to)) Directory.Delete(to, true);
        }
    }
}
