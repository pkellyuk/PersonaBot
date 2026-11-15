using PersonaBot;
using Xunit;

/// <summary>XMEETING.md §3: a bot's own display inside the Linux machine.</summary>
public sealed class BotDisplayTests
{
    private static GuestAccount Researcher() =>
        GuestAccount.For(DefaultPersonas.All.Single(p => p.Id == "researcher"), new WindowsPlatform().ProfileFor(Ubuntu()));

    private static Machine Ubuntu() => new()
    {
        Id = "ubuntu-24.04-x86_64", Name = "Ubuntu", Distribution = "ubuntu-24.04", Architecture = "x86_64", Folder = Path.GetTempPath()
    };

    [Fact]
    public void EachDisplayHasItsOwnPortForwardedFromLoopbackOnly()
    {
        Assert.Equal(",hostfwd=tcp:127.0.0.1:40001-10.0.2.15:5901,hostfwd=tcp:127.0.0.1:40002-10.0.2.15:5902", BotDisplays.Forwards([40001, 40002]));
        Assert.Equal("", BotDisplays.Forwards([]));
        Assert.Throws<ArgumentException>(() => BotDisplays.Forwards([40001, 40001]));
        Assert.Throws<ArgumentException>(() => BotDisplays.Forwards([0]));
        Assert.Throws<ArgumentException>(() => BotDisplays.Forwards(Enumerable.Range(40000, BotDisplays.Count + 1).ToList()));
    }

    [Fact]
    public void TheMachineForwardsBotDisplayPortsOnlyWhenGiven()
    {
        var plain = CloudRuntime.BuildArguments(Ubuntu(), 2, 2048, "", 4444, 4445);
        Assert.Contains("user,model=virtio-net-pci", plain);

        var forwarded = CloudRuntime.BuildArguments(Ubuntu(), 2, 2048, "", 4444, 4445, botDisplayPorts: [40001, 40002]);
        var nic = forwarded[forwarded.ToList().IndexOf("-nic") + 1];
        Assert.Equal("user,model=virtio-net-pci,hostfwd=tcp:127.0.0.1:40001-10.0.2.15:5901,hostfwd=tcp:127.0.0.1:40002-10.0.2.15:5902", nic);
    }

    [Fact]
    public void ADisplayStartsAsTheBotsOwnUserAtTheAskedSizeAndDesktop()
    {
        var script = BotDisplays.StartScript(Researcher(), 3, new GuestResolution(1280, 800), "gnome");
        Assert.Contains("user='researcher'", script);
        Assert.Contains("runuser -u \"$user\" -- /usr/local/bin/personabot-vps 3 1280x800 gnome", script);
        Assert.Contains("/run/personabot-vps/3.log", script);
        // The console's own shell must never exit: the script's exits are inside a subshell.
        Assert.StartsWith("(", script.TrimStart());
        Assert.EndsWith(")", script.TrimEnd());
    }

    [Fact]
    public void TheLauncherKeepsTheDisplayToItsUserAndRunsEveryDesktopTheMainDisplayCan()
    {
        var script = BotDisplays.LauncherScript;
        Assert.Contains("-auth \"$XAUTHORITY\"", script);
        Assert.Contains("xauth -q add", script);
        Assert.Contains("-interface 10.0.2.15", script);
        Assert.Contains("gnome-session --session=$gnome_session", script);
        Assert.Contains("startplasma-x11", script);
        Assert.Contains("startxfce4", script);
        // Written beside its target and moved into place.
        Assert.Contains("mv -f /usr/local/bin/personabot-vps.new /usr/local/bin/personabot-vps", script);
        Assert.DoesNotContain("\r", BotDisplays.LauncherScript.Replace("\r\n", "\n"));
    }

    [Fact]
    public void InstallingBringsTheDisplayServerAndTheDesktopsPackages()
    {
        var script = BotDisplays.InstallScript("gnome");
        Assert.Contains("tigervnc-standalone-server xauth dbus-x11 gnome-session gnome-terminal", script);
        Assert.Contains("systemctl mask --now", script);
        Assert.Throws<ArgumentException>(() => BotDisplays.InstallScript("windows"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public void DisplayNumbersOutsideTheMachinesPortsAreRefused(int number)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BotDisplays.GuestPort(number));
        Assert.Throws<ArgumentOutOfRangeException>(() => BotDisplays.StartScript(Researcher(), number, GuestResolution.Default, "icewm"));
    }

    [Fact]
    public void CommandsAgainstADisplayCarryItsNumberAndTheBotsAuthority()
    {
        var account = Researcher();
        Assert.Equal($"DISPLAY=:2 XAUTHORITY='{account.Home}/.personabot-vps-2.Xauthority' xdotool getmouselocation",
            BotDisplays.OnDisplay(account, 2, "xdotool getmouselocation"));
        Assert.Contains("pkill -u 'researcher' -f '^Xvnc :2 '", BotDisplays.StopScript(account, 2));
    }
}
