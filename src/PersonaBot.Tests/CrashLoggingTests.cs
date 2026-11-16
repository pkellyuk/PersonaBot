using PersonaBot;
using Xunit;

/// <summary>What's kept when a machine dies: the crash report, the machine diary, and the guest's crash logging.</summary>
public sealed class CrashLoggingTests
{
    private static string NewMachineFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pb-crash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    [Fact]
    public void ACrashKeepsTheLogsAndAsksTheNextStartForTheJournal()
    {
        var machine = NewMachineFolder();
        File.WriteAllText(Path.Combine(machine, "guest-boot.log"), "[ 4366.834493] xinit[1353]: Segmentation fault\n[ 4367.318831] Kernel panic - not syncing: Attempted to kill init! exitcode=0x0000000b\n");
        File.WriteAllText(Path.Combine(machine, "qemu.log"), "qemu-system-x86_64: something\n");
        MachineDiary.Write(machine, "test", "qemu-event", "GUEST_PANICKED {\"action\":\"run\"}");
        var folder = CrashReport.Write(machine, "test", "its Linux kernel crashed (a kernel panic)", 0, ["10:55:00 QEMU 9000 MB in use"], DateTimeOffset.Now);

        // The console as it was, before a restart empties it.
        Assert.Contains("Kernel panic", File.ReadAllText(Path.Combine(folder, "guest-boot.log")));
        Assert.True(File.Exists(Path.Combine(folder, "qemu.log")));
        var report = File.ReadAllText(Path.Combine(folder, CrashReport.ReportName));
        foreach (var expected in new[] { "its Linux kernel crashed", "Kernel panic", "QEMU 9000 MB in use", "GUEST_PANICKED", "Programs started on the PC", "Windows System log" })
            Assert.Contains(expected, report);
        // The diary records the crash too.
        Assert.Contains(MachineDiary.Tail(machine, 5), line => line.Contains("crash:") && line.Contains(folder));

        // The next start collects the guest's journal into the same folder, once.
        Assert.Equal(folder, CrashReport.PendingPostMortem(machine));
        CrashReport.CompletePostMortem(machine, folder, "== The kernel's messages from the boot that died ==\nsegfault at 0");
        Assert.Contains("segfault at 0", File.ReadAllText(Path.Combine(folder, CrashReport.PostMortemName)));
        Assert.Null(CrashReport.PendingPostMortem(machine));
    }

    [Fact]
    public void OnlyTheNewestReportsAreKept()
    {
        var machine = NewMachineFolder();
        var start = new DateTimeOffset(2026, 11, 16, 10, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < CrashReport.Kept + 3; i++) CrashReport.Write(machine, "test", "QEMU stopped", 1, [], start.AddMinutes(i));
        var kept = Directory.GetDirectories(Path.Combine(machine, CrashReport.FolderName)).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(CrashReport.Kept, kept.Count);
        Assert.Equal(start.AddMinutes(3).ToString("yyyy-MM-dd_HH-mm-ss"), kept[0]);
    }

    [Fact]
    public void TheDiaryKeepsEachLineOnOneLine()
    {
        var machine = NewMachineFolder();
        MachineDiary.Write(machine, "test", "host", "first\nsecond");
        MachineDiary.Write(machine, "test", "qemu-event", "RESET");
        var lines = MachineDiary.Tail(machine, 10);
        Assert.Equal(2, lines.Count);
        Assert.Contains("host: first | second", lines[0]);
        Assert.EndsWith("qemu-event: RESET", lines[1]);
        Assert.Empty(MachineDiary.Tail(NewMachineFolder(), 10));
    }

    [Fact]
    public void TheGuestReportsCrashingProgramsAndKeepsItsJournal()
    {
        var script = CloudGuestRepair.EnsureScript.Replace("\r\n", "\n");
        // Every crashing program on the console with where it crashed, unthrottled, from now and every start.
        foreach (var setting in new[] { "kernel.printk = 7 4 1 7", "kernel.print-fatal-signals = 1", "debug.exception-trace = 1", "kernel.printk_ratelimit = 0" })
            Assert.Contains(setting, script);
        Assert.Contains("sysctl -q -p /etc/sysctl.d/90-personabot-crash-log.conf", script);
        // The journal on disk, written out often, so the next start can read the boot that died.
        Assert.Contains("Storage=persistent", script);
        Assert.Contains("SyncIntervalSec=10s", script);
        Assert.Contains("journalctl --flush", script);
        // The health line says what's eating memory and whether programs have been crashing.
        Assert.Contains("biggest", script);
        Assert.Contains("program crashes since boot", script);
        // The post-mortem only reads.
        Assert.Contains("journalctl -k -b -1", CloudGuestRepair.PostMortemScript);
        foreach (var word in new[] { "rm ", "restart", "systemctl ", "reboot", "> /" })
            Assert.DoesNotContain(word, CloudGuestRepair.PostMortemScript);
    }
}
