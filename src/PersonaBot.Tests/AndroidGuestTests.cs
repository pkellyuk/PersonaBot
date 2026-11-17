using PersonaBot;
using Xunit;
using Automaton.Core.Services.ComputerUse;

public sealed class AndroidGuestTests
{
    private sealed class Shell : IGuestShell
    {
        public List<string> Commands { get; } = [];
        public Task<string> ExecuteAsync(string script, CancellationToken token = default)
        { Commands.Add(script); return Task.FromResult(""); }
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }

    [Fact]
    public void TouchGesturesAvoidSlowShellRoundTripsWhileTheFingerIsDown()
    {
        var shell = new Shell();
        var input = new AndroidGuestInput(shell, () => new ScreenRect(0, 0, 800, 600));
        input.MoveTo(new ScreenPoint(30, 40));
        input.Button(MouseButton.Left, true);
        Assert.Empty(shell.Commands);
        input.Button(MouseButton.Left, false);
        Assert.Equal("input tap 30 40", Assert.Single(shell.Commands));
        shell.Commands.Clear();
        input.Button(MouseButton.Left, true);
        input.MoveTo(new ScreenPoint(1000, -20));
        Assert.Empty(shell.Commands);
        input.Button(MouseButton.Left, false);
        Assert.StartsWith("input swipe 30 40 799 0 ", Assert.Single(shell.Commands));
    }

    [Fact]
    public void AndroidUsesItsOwnDisksAndPrivatePortsWithEmulatedArmCpu()
    {
        var machine = new Machine { Id = "android", Name = "Android", Distribution = "android-16", Architecture = "aarch64", Folder = "." };
        var arguments = AndroidGuestRuntime.Arguments(machine, 4, 4096, 10001, 10002, 10003);
        Assert.Contains("tcg,thread=multi", arguments);
        Assert.Contains("virt,gic-version=3,highmem=on,highmem-ecam=off", arguments);
        Assert.Contains("user,id=net0,hostfwd=tcp:127.0.0.1:10002-10.0.2.15:5555", arguments);
        Assert.Contains("127.0.0.1:4103", arguments);
        Assert.Contains("file=userdata.qcow2,format=qcow2,if=none,id=data", arguments);
        Assert.Throws<ArgumentException>(() => AndroidGuestRuntime.Arguments(machine, 4, 4096, 10001, 10001, 10003));
    }

    [Fact]
    public void AndroidOnX86UsesThePcBoardTheHypervisorAndASerialConsoleSocket()
    {
        var machine = new Machine { Id = "android", Name = "Android", Distribution = "android-17", Architecture = "x86_64", Folder = "." };
        var arguments = AndroidGuestRuntime.Arguments(machine, 4, 4096, 10001, 10002, 10003, 10004, QemuAcceleration.Whpx);
        Assert.Contains("q35", arguments);
        Assert.Contains("whpx", arguments);
        Assert.DoesNotContain("-cpu", arguments);
        Assert.Contains("socket,id=console,host=127.0.0.1,port=10004,server=on,wait=off,logfile=guest-boot.log", arguments);
        Assert.Contains("user,id=net0,hostfwd=tcp:127.0.0.1:10002-10.0.2.15:5555", arguments);
        Assert.Contains(arguments, a => a.StartsWith("console=ttyS0 "));
        Assert.Contains(arguments, a => a.EndsWith(Path.Combine("AndroidImages", "17-x86_64", "image", "kernel")));
        // Android 17's vendor services open console ports beyond the sixteen the ARM64 image needs.
        Assert.Equal(30, arguments.Count(a => a.StartsWith("virtconsole,")));
        Assert.Contains("tcg,thread=multi", AndroidGuestRuntime.Arguments(machine, 4, 4096, 10001, 10002, 10003, 10004));
        var sound = AndroidGuestRuntime.Arguments(machine, 4, 4096, 10001, 10002, 10003, 10004, QemuAcceleration.Whpx, sound: true);
        Assert.Contains("dsound,id=audio0", sound);
        Assert.Contains("virtio-sound-pci,audiodev=audio0,addr=07.0,streams=1", sound);
        Assert.DoesNotContain(sound, a => a.StartsWith("virtio-gpu-gl", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => AndroidGuestRuntime.Arguments(machine, 4, 4096, 10001, 10002, 10003, 10003));
        Assert.Throws<ArgumentException>(() => AndroidGuestRuntime.Arguments(machine, 4, 4096, 10001, 10002, 10003));
    }

    [Fact]
    public void AndroidImagesExistOnlyForTheArchitecturesTheyWereBuiltFor()
    {
        Assert.Equal("prepare_android.py", AndroidGuestInstaller.For("android-16", "aarch64")!.Script);
        Assert.Equal("prepare_cuttlefish.py", AndroidGuestInstaller.For("android-17", "x86_64")!.Script);
        Assert.Null(AndroidGuestInstaller.For("android-16", "x86_64"));
        Assert.Null(AndroidGuestInstaller.For("android-17", "aarch64"));
        Assert.True(AndroidGuestInstaller.IsAndroid("android-17"));
        Assert.False(AndroidGuestInstaller.IsAndroid("debian-13"));
        Assert.All(AndroidGuestInstaller.Images, image => { Assert.StartsWith("https://", image.Url); Assert.Equal(64, image.Sha256.Length); });
    }

    [Fact]
    public void TheConsoleSetupCountsOnlyTheShellsOwnSuccessLine()
    {
        Assert.False(AndroidSerialConsole.Succeeded("console:/ $ " + AndroidSerialConsole.Setup));
        Assert.False(AndroidSerialConsole.Succeeded("ip: SIOCSIFFLAGS: No such device\r\nPB_SETUP_1_OK\r\n"));
        Assert.True(AndroidSerialConsole.Succeeded(AndroidSerialConsole.Setup + "\r\nPB_SETUP_0_OK\r\nconsole:/ $ "));
    }

    [Fact]
    public void AndroidOnX86TellsTheBotItsSpeedAndNotToRestartAndroid()
    {
        var fast = GuestProfile.ForAndroidMachine(17, "x86-64", emulated: false);
        Assert.Contains("Android 17 x86-64", fast.SystemPrompt);
        Assert.Contains("Windows hypervisor", fast.SystemPrompt);
        Assert.Contains("software graphics", fast.SystemPrompt);
        Assert.Contains("Do not restart Android itself", fast.SystemPrompt);
        Assert.Equal(GuestAccountStyle.Android, fast.AccountStyle);
        Assert.Contains("CPU is emulated", GuestProfile.ForAndroidMachine(17, "x86-64", emulated: true).SystemPrompt);
    }

    [Fact]
    public void AndroidBotShellKeepsAndroidPathsAndDoesNotAssumeX11OrApt()
    {
        var profile = GuestProfile.AndroidGuest;
        var account = GuestAccount.For(DefaultPersonas.All[1], profile);
        Assert.StartsWith("/data/local/tmp/personabot/", account.Home);
        var script = account.Wrap("getprop ro.build.version.release");
        Assert.Contains("/system/bin/sh", script);
        Assert.DoesNotContain("/bin/su", script);
        Assert.DoesNotContain("personabot-browser", script);
        Assert.Equal("getprop test", BotTerminal.VisibleCommand("getprop test", account));
        Assert.Equal("cat test", BotTerminal.WithNote("test", "cat test", account));
        Assert.Contains("software graphics", profile.SystemPrompt);
        Assert.Contains("no apt", profile.SystemPrompt);
    }
}
