using PersonaBot;
using Xunit;

/// <summary>
/// DISTROS.md phase 3: the Windows Hypervisor Platform is detected and used for the host's own
/// architecture (falling back to emulation), the speed hints follow it, and the setup wizard recommends
/// Ubuntu 24.04 minimal on the host's architecture.
/// </summary>
[Collection(SessionCollection.Name)]
public sealed class HypervisorTests
{
    [Theory]
    [InlineData("x86_64", "x86_64", true, true, "whpx")]
    [InlineData("x86_64", "x86_64", true, false, "tcg")]
    [InlineData("x86_64", "x86_64", false, true, "tcg")]
    [InlineData("aarch64", "x86_64", true, true, "tcg")]
    [InlineData("aarch64", "aarch64", true, true, "whpx")]
    public void TheHypervisorIsUsedOnlyForTheHostsOwnArchitectureWhenAllowed(string guest, string host, bool hypervisor, bool allowed, string expected)
    {
        Assert.Equal(expected, QemuAcceleration.Choose(guest, host, hypervisor, allowed));
    }

    [Fact]
    public void AcceleratorArgumentsFollowQemusGuide()
    {
        Assert.Equal(["-accel", "whpx"], QemuAcceleration.Arguments("whpx", "x86_64"));
        Assert.Equal(["-accel", "whpx", "-cpu", "host"], QemuAcceleration.Arguments("whpx", "aarch64"));
        Assert.Equal(["-accel", "tcg,thread=multi", "-cpu", "max"], QemuAcceleration.Arguments("tcg", "x86_64"));
        Assert.Throws<ArgumentException>(() => QemuAcceleration.Arguments("hvf", "x86_64"));
    }

    [Fact]
    public void BothRuntimesPassTheAccelerator()
    {
        var machine = new Machine { Id = "ubuntu-24.04-x86_64", Name = "Ubuntu", Distribution = "ubuntu-24.04", Architecture = "x86_64", Folder = "." };
        var cloud = CloudRuntime.BuildArguments(machine, 2, 4096, "", 1111, 2222, QemuAcceleration.Whpx).ToList();
        Assert.Equal("whpx", cloud[cloud.IndexOf("-accel") + 1]);
        Assert.DoesNotContain("-cpu", cloud);
        Assert.Contains("q35", cloud);
        Assert.Contains("tcg,thread=multi", CloudRuntime.BuildArguments(machine, 2, 4096, "", 1111, 2222));
        // A guest reboot hangs QEMU under WHPX (15 Nov 2026): it exits instead and PersonaBot starts it again.
        Assert.Contains("-no-reboot", cloud);
        Assert.DoesNotContain("-no-reboot", CloudRuntime.BuildArguments(machine, 2, 4096, "", 1111, 2222));
        var tinyCore = QemuRuntime.BuildArguments(new Settings { CpuCount = 2, MemoryMb = 2048 }, 1111, 2222, QemuAcceleration.Whpx).ToList();
        Assert.Equal("whpx", tinyCore[tinyCore.IndexOf("-accel") + 1]);
        Assert.DoesNotContain("-cpu", tinyCore);
        Assert.Equal(1, tinyCore.Count(a => a == "-accel"));
    }

    [Fact]
    public void DetectionAnswersWithoutThrowingAndAdvisesWhenOff()
    {
        // The real answer depends on the PC; on one without the feature the platform explains how to turn it on.
        var present = WindowsHypervisor.IsPresent;
        var platform = new WindowsPlatform();
        Assert.Equal(WindowsHypervisor.Name, platform.HypervisorName);
        if (!present)
        {
            Assert.False(platform.HasHypervisor);
            Assert.False(platform.UsesHypervisor(new Settings()));
            Assert.Contains("optionalfeatures.exe", platform.HypervisorAdvice);
        }
        else if (WindowsHypervisor.Failure == null)
        {
            Assert.True(platform.UsesHypervisor(new Settings()));
            Assert.False(platform.UsesHypervisor(new Settings { UseHypervisor = false }));
        }
        Assert.True(new Settings().UseHypervisor);
    }

    [Fact]
    public void WindowsInstallsOnlyTheOfferedCloudImages()
    {
        var platform = new WindowsPlatform();
        Assert.All(MachineCatalog.Entries.Where(e => e.Offered), e => Assert.True(platform.CanInstall(e)));
        Assert.All(MachineCatalog.Entries.Where(e => !e.Offered), e => Assert.False(platform.CanInstall(e)));
    }

    [Fact]
    public void TheWizardRecommendsUbuntuOnTheHostsArchitecture()
    {
        var offered = MachineCatalog.Entries.Where(e => e.Offered).ToList();
        Assert.Equal(("ubuntu-24.04", "x86_64"), Pick(MachineCatalog.Recommended(offered, "x86_64")));
        Assert.Equal(("ubuntu-24.04", "aarch64"), Pick(MachineCatalog.Recommended(offered, "aarch64")));
        var debianOnly = offered.Where(e => e.Distribution == "debian-13").ToList();
        Assert.Equal(("debian-13", "aarch64"), Pick(MachineCatalog.Recommended(debianOnly, "aarch64")));
        Assert.Equal(("debian-13", "aarch64"), Pick(MachineCatalog.Recommended(debianOnly.Where(e => e.Architecture == "aarch64").ToList(), "x86_64")));
        Assert.Null(MachineCatalog.Recommended([], "x86_64"));

        static (string, string) Pick(CatalogueEntry? entry) => (entry!.Distribution, entry.Architecture);
    }

    [Fact]
    public void RegisteringTheOriginalIsOnceOnly()
    {
        var original = ("tinycore-17", "x86_64", "Tiny Core 17.1 · x86-64");
        var store = new MachineStore(original, registerOriginal: false);
        var first = store.RegisterOriginal(original);
        var second = store.RegisterOriginal(original);
        Assert.Equal(first.Id, second.Id);
        Assert.Single(store.All, m => m.IsOriginal);
        Assert.False(store.IsEmpty);
    }

    [Fact]
    public void TinyCoreBotsAreToldWhetherTheyAreEmulated()
    {
        Assert.Contains("TCG software emulation", GuestProfile.QemuTinyCore.MachineDescription);
        Assert.DoesNotContain("TCG", GuestProfile.QemuTinyCoreHypervisor.MachineDescription);
        Assert.Contains("Windows hypervisor", GuestProfile.QemuTinyCoreHypervisor.MachineDescription);
        Assert.Contains("seconds. The guest is Tiny Core Linux", GuestProfile.QemuTinyCore.MachineDescription.Replace("\r", "").Replace("\n", " "));
    }

    [Fact]
    public void QemusReasonIsItsLastLogLine()
    {
        var path = Path.Combine(Path.GetTempPath(), $"qemu-{Guid.NewGuid():N}.log");
        try
        {
            File.WriteAllText(path, "warning: something\nqemu-system-x86_64.exe: -accel whpx: No accelerator found\n\n");
            Assert.Equal("qemu-system-x86_64.exe: -accel whpx: No accelerator found", QemuLog.LastLine(path));
            Assert.Equal("", QemuLog.LastLine(path + ".missing"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

/// <summary>Telling a guest restart (first-boot setup ends with one) from QEMU failing, by the kernel's last words.</summary>
public sealed class GuestRestartTests
{
    [Fact]
    public void ARestartIsToldApartFromAPowerOff()
    {
        // The last lines of the 15 Nov 2026 boot log, when the reprovisioned Ubuntu machine rebooted.
        const string restarted = "[  OK  ] Reached target reboot.target - System Reboot.\n[   23.211063] reboot: Restarting system\n";
        Assert.True(CloudRuntime.GuestRestarted(restarted));
        Assert.False(CloudRuntime.GuestRestarted("[   40.1] reboot: Power down\n"));
        Assert.False(CloudRuntime.GuestRestarted(""));
        Assert.InRange(CloudRuntime.MaxGuestRestarts, 1, 5);
    }
}
