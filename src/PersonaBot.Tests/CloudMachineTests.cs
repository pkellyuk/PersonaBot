using System.Text;
using DiscUtils.Iso9660;
using PersonaBot;
using Xunit;

/// <summary>Debian and Ubuntu machines (DISTROS.md phase 2): images, checksums, first-boot seed, QEMU arguments and progress.</summary>
public sealed class CloudMachineTests
{
    private static Machine Make(string distribution, string architecture, string folder) => new()
    {
        Id = $"{distribution}-{architecture}", Name = $"{distribution} {architecture}", Distribution = distribution, Architecture = architecture,
        Folder = folder, ScreenWidth = 1600, ScreenHeight = 900
    };

    [Fact]
    public async Task ANewStartWaitsForTheLastQemuToLetGoOfTheBootLog()
    {
        var folder = Directory.CreateTempSubdirectory("personabot-bootlog-").FullName;
        try
        {
            var log = Path.Combine(folder, "guest-boot.log");
            await File.WriteAllTextAsync(log, "old boot output");
            var said = new List<string>();
            // The last QEMU still has the log open, as after a quick restart; it lets go a moment later.
            var held = new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var release = Task.Delay(800).ContinueWith(_ => held.Dispose());
            await CloudRuntime.ClearBootLogAsync(log, "Ubuntu", said.Add, TimeSpan.FromSeconds(20), CancellationToken.None);
            await release;
            Assert.Equal("", await File.ReadAllTextAsync(log));
            Assert.Equal(["Waiting for the last run of Ubuntu to finish closing…"], said);
            // One that never lets go fails plainly instead of hanging.
            using (new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                var ex = await Assert.ThrowsAsync<IOException>(() => CloudRuntime.ClearBootLogAsync(log, "Ubuntu", _ => { }, TimeSpan.FromMilliseconds(600), CancellationToken.None));
                Assert.Contains("still closing", ex.Message);
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void AMachineThatStopsByItselfSaysWhy()
    {
        // The end of the Ubuntu machine's log on 16 Nov 2026, when systemd crashed and took the kernel with it.
        const string panic = """
            [ 1218.477] systemd[1]: segfault at 70b6883fffb0 ip 00005fc37a02efdf sp 00007ffed872ac40 error 46 in systemd[5fc37a025000+b000]
            [ 1218.696] Kernel panic - not syncing: Attempted to kill init! exitcode=0x0000008b
            [ 1218.698] CPU: 11 PID: 1 Comm: systemd Not tainted 6.8.0-147-generic #147-Ubuntu
            """;
        Assert.Equal("its Linux kernel crashed (a kernel panic)", CloudRuntime.WhyStopped(panic, "WHPX: Failed to set register 00002095", 0));
        Assert.Contains("restarted itself", CloudRuntime.WhyStopped("[ 9.1] reboot: Restarting system\n", null, 0));
        Assert.Equal("it was shut down from inside", CloudRuntime.WhyStopped("[ 9.1] reboot: Power down\n", null, 0));
        Assert.Equal("QEMU stopped: qemu: out of memory", CloudRuntime.WhyStopped("booting\n", "qemu: out of memory", 1));
        Assert.Equal("QEMU stopped with code -1", CloudRuntime.WhyStopped("booting\n", null, -1));
    }

    [Fact]
    public void EveryOfferedLinuxMachineHasACloudImage()
    {
        foreach (var entry in MachineCatalog.Entries.Where(e => e.Offered && !e.Distribution.StartsWith("android-")))
        {
            var image = CloudImages.For(Make(entry.Distribution, entry.Architecture, Path.GetTempPath()));
            Assert.NotNull(image);
            Assert.StartsWith("https://", image!.BaseUrl);
            Assert.Contains(entry.Architecture == "x86_64" ? "amd64" : "arm64", image.FileName);
        }
    }

    [Fact]
    public void ChecksumsReadInBothPublishedFormats()
    {
        var debian = "aa11  debian-13-genericcloud-arm64.qcow2\nBB22  debian-13-genericcloud-amd64.qcow2\n";
        var ubuntu = "cc33 *ubuntu-24.04-minimal-cloudimg-amd64.img\ndd44 *ubuntu-24.04-minimal-cloudimg-arm64.img\n";
        Assert.Equal("bb22", CloudImages.ReadChecksum(debian, "debian-13-genericcloud-amd64.qcow2"));
        Assert.Equal("dd44", CloudImages.ReadChecksum(ubuntu, "ubuntu-24.04-minimal-cloudimg-arm64.img"));
        Assert.Throws<IOException>(() => CloudImages.ReadChecksum(debian, "missing.img"));
    }

    [Fact]
    public void TheCloudConfigCarriesTheScriptAndTheRightBrowser()
    {
        var debian = CloudImages.BuildCloudConfig("debian-13");
        var ubuntu = CloudImages.BuildCloudConfig("ubuntu-24.04");
        Assert.StartsWith("#cloud-config\n", debian);
        Assert.Contains("  - firefox-esr", debian);
        Assert.DoesNotContain("firefox-esr", ubuntu);
        Assert.Contains("  - xterm", ubuntu);
        var encoded = ubuntu.Split('\n').Single(l => l.TrimStart().StartsWith("content: ", StringComparison.Ordinal)).Trim()["content: ".Length..];
        var script = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        Assert.StartsWith("#!/bin/bash", script);
        Assert.Contains("packages.mozilla.org", script);
        Assert.Contains(GuestNames.BootReady, script);
        Assert.DoesNotContain("\r", script);
    }

    [Fact]
    public void TheSeedIsACidataIso()
    {
        var folder = Path.Combine(Path.GetTempPath(), "personabot-seed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var machine = Make("ubuntu-24.04", "x86_64", folder);
            CloudInstaller.WriteSeed(machine);
            using var stream = File.OpenRead(Path.Combine(folder, "seed.iso"));
            using var iso = new CDReader(stream, joliet: true);
            Assert.Equal("cidata", iso.VolumeLabel, ignoreCase: true);
            using var meta = new StreamReader(iso.OpenFile("meta-data", FileMode.Open));
            Assert.Contains("instance-id: personabot-ubuntu-24.04-x86_64-", meta.ReadToEnd());
            using var user = new StreamReader(iso.OpenFile("user-data", FileMode.Open));
            Assert.Equal(CloudImages.BuildCloudConfig("ubuntu-24.04"), user.ReadToEnd());
            var written = File.GetLastWriteTimeUtc(Path.Combine(folder, "seed.iso"));
            CloudInstaller.WriteSeed(machine); // unchanged config: left alone
            Assert.Equal(written, File.GetLastWriteTimeUtc(Path.Combine(folder, "seed.iso")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void AProvisionedMachineKeepsItsCloudInitIdentity()
    {
        // 16 Nov 2026: an update changed the guest scripts, the seed's instance-id changed with them, cloud-init took the
        // existing machine for a new one, and that start ended in emergency mode. Once provisioned, the identity stays.
        var folder = Path.Combine(Path.GetTempPath(), "personabot-seed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var machine = Make("ubuntu-24.04", "x86_64", folder);
            static Machine As(Machine m, string user) => new()
            {
                Id = m.Id, Name = m.Name, Distribution = m.Distribution, Architecture = m.Architecture, Folder = m.Folder,
                ScreenWidth = m.ScreenWidth, ScreenHeight = m.ScreenHeight, DesktopUser = user
            };
            string InstanceId()
            {
                using var stream = File.OpenRead(Path.Combine(folder, "seed.iso"));
                using var iso = new CDReader(stream, joliet: true);
                using var meta = new StreamReader(iso.OpenFile("meta-data", FileMode.Open));
                return meta.ReadLine()!;
            }
            CloudInstaller.WriteSeed(machine);
            var original = InstanceId();

            // Not provisioned yet: a changed configuration (another desktop user here) gets a new seed and identity.
            machine = As(machine, "alice");
            CloudInstaller.WriteSeed(machine);
            var beforeProvisioning = InstanceId();
            Assert.NotEqual(original, beforeProvisioning);

            // Provisioned: the configuration changes again, but the seed and its identity stay as they were.
            File.WriteAllText(Path.Combine(folder, CloudInstaller.ProvisionedName), "done\n");
            machine = As(machine, "bob");
            CloudInstaller.WriteSeed(machine);
            Assert.Equal(beforeProvisioning, InstanceId());

            // A provisioned machine whose seed went missing gets it back under the same identity.
            File.Delete(Path.Combine(folder, "seed.iso"));
            CloudInstaller.WriteSeed(machine);
            Assert.Equal(beforeProvisioning, InstanceId());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ABiggerDiskSizeGrowsTheDiskButNeverShrinksIt()
    {
        // The bundled QEMU tools (git-ignored, built by scripts/qemu); skipped where they aren't built.
        var qemuFolder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "artifacts", "qemu-shared-gpu"));
        var qemuImg = Path.Combine(qemuFolder, "qemu-img.exe");
        if (!File.Exists(qemuImg)) return;
        var folder = Path.Combine(Path.GetTempPath(), "personabot-disk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var machine = Make("ubuntu-24.04", "x86_64", folder);
            await VmImage.RunAsync(qemuImg, folder, CancellationToken.None, "create", "-f", "qcow2", CloudInstaller.DiskName, "1G");
            async Task<long> Size() => CloudInstaller.VirtualSize(await VmImage.RunAsync(qemuImg, folder, CancellationToken.None, "info", "--output=json", CloudInstaller.DiskName));
            var said = new List<string>();
            var settings = new Settings { QemuPath = Path.Combine(qemuFolder, "qemu-system-x86_64.exe"), DiskGb = 3 };

            await CloudInstaller.GrowDiskAsync(machine, settings, said.Add, CancellationToken.None);
            Assert.Equal(3L << 30, await Size());
            Assert.Contains(said, s => s.Contains("from 1 GB to 3 GB", StringComparison.Ordinal));
            Assert.Contains(MachineDiary.Tail(folder, 5), l => l.Contains("disk grown from 1 GB to 3 GB", StringComparison.Ordinal));

            // A smaller setting never shrinks it, and the same size does nothing.
            said.Clear();
            await CloudInstaller.GrowDiskAsync(machine, new Settings { QemuPath = settings.QemuPath, DiskGb = 2 }, said.Add, CancellationToken.None);
            await CloudInstaller.GrowDiskAsync(machine, settings, said.Add, CancellationToken.None);
            Assert.Equal(3L << 30, await Size());
            Assert.Empty(said);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void QemuImgInfoGivesTheGuestsDiskSize() =>
        Assert.Equal(10737418240L, CloudInstaller.VirtualSize("""{ "virtual-size": 10737418240, "filename": "desktop.qcow2", "format": "qcow2", "actual-size": 9264168960 }"""));

    [Fact]
    public void ProgramShadowStacksAreSwitchedOffFromTheNextStart()
    {
        // 16 Nov 2026: shadow-stack faults (error 0x44/0x46) in unrelated programs, all on one virtual CPU, all at one
        // address, under the Windows hypervisor. The kernel's switch goes into GRUB's defaults, once.
        var script = CloudGuestRepair.EnsureScript.Replace("\r\n", "\n");
        Assert.Contains("GRUB_CMDLINE_LINUX_DEFAULT=\"$GRUB_CMDLINE_LINUX_DEFAULT clearcpuid=user_shstk\"", script);
        Assert.Contains("/etc/default/grub.d/90-personabot-no-shadow-stacks.cfg", script);
        Assert.Contains("update-grub", script);
        Assert.Contains("grep -qw user_shstk /proc/cpuinfo", script);
        Assert.Contains(CloudGuestRepair.ShadowStackMarker, script);
    }

    [Fact]
    public void LinuxGrowsIntoABiggerDiskAtEveryStart()
    {
        var script = CloudGuestRepair.EnsureScript.Replace("\r\n", "\n");
        Assert.Contains("growpart \"/dev/$personabot_disk\" \"$personabot_partno\"", script);
        Assert.Contains("resize2fs \"$personabot_root\"", script);
        Assert.Contains(CloudGuestRepair.DiskGrownMarker + ": / grew from", script);
    }

    [Fact]
    public void QemuArgumentsSuitEachArchitecture()
    {
        var x86 = CloudRuntime.BuildArguments(Make("ubuntu-24.04", "x86_64", "."), 2, 4096, "", 1111, 2222);
        Assert.Contains("q35", x86);
        Assert.Contains("virtio-gpu-pci,xres=1600,yres=900", x86);
        Assert.DoesNotContain(x86, a => a.Contains("pflash", StringComparison.Ordinal));
        var arm = CloudRuntime.BuildArguments(Make("debian-13", "aarch64", "."), 2, 4096, @"C:\qemu\share", 1111, 2222);
        Assert.Contains("virt", arm);
        Assert.Contains(arm, a => a.StartsWith("if=pflash,format=raw,readonly=on,file=", StringComparison.Ordinal) && a.EndsWith("edk2-aarch64-code.fd", StringComparison.Ordinal));
        Assert.Contains("tcg,thread=multi", arm);
        Assert.Throws<ArgumentOutOfRangeException>(() => CloudRuntime.BuildArguments(Make("debian-13", "aarch64", "."), 2, 4096, "", 5, 5));
        Assert.EndsWith("qemu-system-aarch64.exe", CloudRuntime.QemuFor(@"C:\Program Files\qemu\qemu-system-x86_64.exe", "aarch64"));
    }

    [Theory]
    [InlineData("boot\nPERSONABOT_PROGRESS Installing Firefox\n[  12.3] cloud-init[812]: x\n", "Installing Firefox")]
    [InlineData("[  5.0] cloud-init[1]: Cloud-init v. 24.1 running 'init'\n", "Preparing Linux")]
    [InlineData("[\u001b[0;32m OK \u001b[0m] Reached target \u001b[0;1;39mcloud-init.target\u001b[0m - Cloud-init target.\n", "Starting the desktop and Firefox")]
    [InlineData("PERSONABOT_PROGRESS \u001b[32mInstalling Firefox\u001b[0m\r\n", "Installing Firefox")]
    [InlineData("PERSONABOT_PROGRESS Preparing the desktop user\n[76.4] reboot: Restarting system\n", "Restarting into the desktop")]
    [InlineData("[20] cloud-init[1]: finished at time\nPERSONABOT_BOOT_READY\n", "Desktop ready")]
    [InlineData("nothing yet\n", null)]
    public void ProgressComesFromTheBootLog(string log, string? expected)
    {
        Assert.Equal(expected, CloudRuntime.LatestProgress(log));
    }

    [Fact]
    public void CloudMachinesUseDebianAccountsAndApt()
    {
        var profile = GuestProfile.ForCloudMachine("Ubuntu 24.04 minimal · x86-64", "x86-64", "Windows", emulated: true);
        Assert.Equal((GuestAccountStyle.Debian, "personabot", "/home/personabot"), (profile.AccountStyle, profile.DesktopUser, profile.DesktopHome));
        Assert.Contains("apt-get", profile.PackageHint);
        Assert.Contains("software emulation", profile.MachineDescription);
        var researcher = GuestAccount.For(DefaultPersonas.All.Single(p => p.Id == "researcher"), profile);
        Assert.Contains("useradd", researcher.ProvisionScript());
        var prompt = profile.BuildSystemPrompt(DefaultPersonas.All[0], DefaultPersonas.All);
        Assert.Contains("Ubuntu 24.04 minimal", prompt);
        // The Website Tester has a Linux user of its own here, not the desktop's (XMEETING.md §3).
        Assert.Contains("user tester, home folder /home/tester", prompt);
    }

    [Fact]
    public void WindowsRunsTinyCoreAndTheCatalogue()
    {
        var platform = new WindowsPlatform();
        var original = new Machine { Id = Machine.OriginalId, Name = "Tiny Core", Distribution = "tinycore-17", Architecture = "x86_64", Folder = Settings.VmDirectory };
        Assert.Null(platform.CannotRun(original));
        // Tiny Core's profile follows this PC: the hypervisor one when WHPX is on and chosen, else emulated.
        Assert.Same(platform.UsesHypervisor(Settings.Load()) ? GuestProfile.QemuTinyCoreHypervisor : GuestProfile.QemuTinyCore, platform.ProfileFor(original));
        var ubuntu = Make("ubuntu-24.04", "x86_64", Path.GetTempPath());
        Assert.Equal(GuestAccountStyle.Debian, platform.ProfileFor(ubuntu).AccountStyle);
        Assert.NotNull(platform.CannotRun(Make("gentoo", "x86_64", Path.GetTempPath())));
        Assert.False(platform.IsInstalled(Make("ubuntu-24.04", "x86_64", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")))));
    }

    [Theory]
    [InlineData("x86_64", "ich9-intel-hda")]
    [InlineData("aarch64", "intel-hda")]
    public void SoundIsAnOutputOnlyHdaCardPlayedOnThePc(string architecture, string controller)
    {
        var sound = CloudSound.Arguments(architecture);
        Assert.Equal(["-audiodev", $"dsound,id={CloudSound.AudioDevId}", "-device", $"{controller},id=personabot-hda",
            "-device", $"hda-output,bus=personabot-hda.0,audiodev={CloudSound.AudioDevId}"], sound);
        // No microphone: hda-duplex and hda-micro would give the guest an input.
        Assert.DoesNotContain(sound, a => a.Contains("hda-duplex", StringComparison.Ordinal) || a.Contains("hda-micro", StringComparison.Ordinal));
        var machine = Make("ubuntu-24.04", architecture, ".");
        var with = CloudRuntime.BuildArguments(machine, 2, 4096, @"C:\qemu\share", 1111, 2222, sound: sound);
        var without = CloudRuntime.BuildArguments(machine, 2, 4096, @"C:\qemu\share", 1111, 2222);
        Assert.Equal(without.Concat(sound), with);
        Assert.DoesNotContain("-audiodev", without);
    }

    [Fact]
    public void SoundCanBeWrittenToAWavFileInstead()
    {
        var sound = CloudSound.Arguments("x86_64", @"C:\checks\a,b\sound.wav");
        // QEMU option values double a comma.
        Assert.Equal(@"wav,id=personabot-sound,path=C:\checks\a,,b\sound.wav", sound[1]);
    }

    [Theory]
    [InlineData("qemu-system-x86_64.exe: Could not initialize DirectSoundCapture: No sound driver is available for use", true)]
    [InlineData("qemu-system-x86_64.exe: Could not initialize DirectSound: No sound driver is available for use", true)]
    [InlineData("qemu-system-x86_64.exe: Could not create DirectSoundCapture instance", true)]
    [InlineData("qemu-system-x86_64.exe: -accel whpx: No accelerator found", false)]
    [InlineData("qemu-system-x86_64.exe: cannot set up guest memory", false)]
    [InlineData("", false)]
    public void OnlyDirectSoundStartupErrorsTriggerTheAudioFallback(string reason, bool expected)
    {
        Assert.Equal(expected, QemuAudio.IsDirectSoundStartupFailure(reason));
    }

    [Fact]
    public void NewMachinesGetTheSoundPackagesAndTheAudioGroup()
    {
        foreach (var distribution in new[] { "ubuntu-24.04", "debian-13" })
        {
            var config = CloudImages.BuildCloudConfig(distribution);
            Assert.Contains("    groups: [video, render, audio]\n", config);
            foreach (var package in CloudSound.Packages.Split(' ')) Assert.Contains("\n  - " + package + "\n", config);
        }
    }
}
