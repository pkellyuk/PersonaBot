using PersonaBot;
using System.Text.Json;
using Xunit;

public sealed class StartupRecoveryTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }

    [Fact]
    public void NormalStartupHasAnAbsoluteDeadlineEvenWhenLogsKeepGrowing()
    {
        var clock = new Clock();
        var deadline = new StartupDeadline(false, false, clock);
        Assert.Null(deadline.Check(100));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.NotNull(deadline.Check(200));
    }

    [Fact]
    public void FirstInstallDetectsStallsButAllowsActiveProvisioning()
    {
        var clock = new Clock();
        var deadline = new StartupDeadline(true, false, clock);
        Assert.Null(deadline.Check(100));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(deadline.Check(200));
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Contains("progress", deadline.Check(200)!);
    }

    [Fact]
    public void RescueUsesReadOnlySourceAndAnIsolatedNetwork()
    {
        var args = RescueVm.BuildArguments("rescue.qcow2", "original.qcow2", 12345, false, "tcg");
        Assert.Contains(args, a => a.Contains("original.qcow2") && a.Contains("readonly=on"));
        Assert.Contains(args, a => a.Contains("original.qcow2") && a.Contains("if=none"));
        Assert.DoesNotContain(args, a => a.Contains("virtio-blk-pci"));
        Assert.Equal("user,model=virtio-net-pci,restrict=on", args[args.ToList().IndexOf("-nic") + 1]);
        Assert.DoesNotContain(args, a => a.Contains("hostfwd"));
        Assert.Contains(args, a => a.Contains("host=127.0.0.1"));
        Assert.Contains("ro,noload", RescueVm.InspectionScript(false));
        Assert.DoesNotContain("e2fsck -p", RescueVm.InspectionScript(false));
        Assert.Contains("e2fsck -p", RescueVm.InspectionScript(true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedSwapRestoresOriginalOrKeepsCompletedSwap(bool completed)
    {
        var folder = Path.Combine(Path.GetTempPath(), "pb-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var backup = "desktop-rescue-test-original.qcow2";
            File.WriteAllText(Path.Combine(folder, backup), "original");
            if (completed) File.WriteAllText(Path.Combine(folder, CloudInstaller.DiskName), "repaired");
            File.WriteAllText(Path.Combine(folder, "rescue-swap.json"), JsonSerializer.Serialize(new { Backup = backup, Candidate = "desktop-rescue-test-candidate.qcow2" }));
            RecoveryDiskSwap.RecoverInterrupted(folder);
            Assert.Equal(completed ? "repaired" : "original", File.ReadAllText(Path.Combine(folder, CloudInstaller.DiskName)));
            Assert.False(File.Exists(Path.Combine(folder, "rescue-swap.json")));
            Assert.Equal(completed, File.Exists(Path.Combine(folder, backup)));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task ARepairCannotOverwriteChangesMadeSinceRescue()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pb-stale-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "recovery", "test"));
        try
        {
            var disk = Path.Combine(folder, CloudInstaller.DiskName);
            File.WriteAllText(disk, "new work after rescue");
            var result = new RescueResult("Test", "report.txt", Path.Combine(folder, "recovery", "test", "repaired.qcow2"), "old fingerprint");
            var machine = new Machine { Id = "test", Name = "Test", Distribution = "debian-13", Architecture = "x86_64", Folder = folder };
            await Assert.ThrowsAsync<IOException>(() => RecoveryDiskSwap.ApplyAsync(machine, new Settings(), result, CancellationToken.None));
            Assert.Equal("new work after rescue", File.ReadAllText(disk));
            Assert.False(File.Exists(Path.Combine(folder, "rescue-swap.json")));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void InterruptedSwapRejectsPathsOutsideTheMachine()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pb-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "rescue-swap.json"), JsonSerializer.Serialize(new { Backup = "../other.qcow2", Candidate = "desktop-rescue-test.qcow2" }));
            Assert.Throws<IOException>(() => RecoveryDiskSwap.RecoverInterrupted(folder));
        }
        finally { Directory.Delete(folder, true); }
    }
}
