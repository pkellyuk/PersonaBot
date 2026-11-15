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
