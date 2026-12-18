using Automaton.Core.Services.ComputerUse;
using PersonaBot;
using Xunit;

/// <summary>XMEETING.md §3: each bot's tools work on its own screen, and its shell, terminal and browser open there.</summary>
public sealed class OwnScreenTests
{
    private static readonly GuestProfile Ubuntu = new WindowsPlatform().ProfileFor(new Machine
    {
        Id = "ubuntu-24.04-x86_64", Name = "Ubuntu", Distribution = "ubuntu-24.04", Architecture = "x86_64", Folder = Path.GetTempPath()
    });

    private static GuestAccount Account(string persona) => GuestAccount.For(DefaultPersonas.All.Single(p => p.Id == persona), Ubuntu);

    private static (GuestTools Tools, Screen Main, Screen Own, Shell Shell, List<string> Asked) Build(bool ownScreens = true)
    {
        var main = new Screen(0);
        var own = new Screen(3);
        var shell = new Shell();
        var asked = new List<string>();
        var tools = new GuestTools(new GuestComputer(main), shell);
        if (ownScreens) tools.OwnScreens = (account, _) => { asked.Add(account.User); return Task.FromResult<IBotScreen>(own); };
        return (tools, main, own, shell, asked);
    }

    [Fact]
    public async Task ABotsKeysGoToItsOwnScreenNotTheMainDisplay()
    {
        var (tools, main, own, _, asked) = Build();
        using var _ = tools;
        await tools.ExecuteAsync("cu_begin", """{"reason":"test"}""", CancellationToken.None, Account("researcher"));
        await tools.ExecuteAsync("cu_key", """{"keys":"enter"}""", CancellationToken.None, Account("researcher"));

        Assert.Contains("keys:enter", own.Input.Events);
        Assert.DoesNotContain("keys:enter", main.Input.Events);
        Assert.All(asked, user => Assert.Equal("researcher", user));
    }

    [Fact]
    public async Task APersonCanAskABotOntoTheMainDisplayAndBackAgain()
    {
        var (tools, main, own, shell, _) = Build();
        using var _d = tools;
        var researcher = Account("researcher");
        Assert.True(tools.SetOnMainDisplay(researcher, onMain: true));
        Assert.False(tools.SetOnMainDisplay(researcher, onMain: true));
        Assert.True(tools.IsOnMainDisplay(researcher));
        Assert.False(tools.UsesOwnScreen(researcher));
        // Only this bot: the others keep their own screens.
        Assert.True(tools.UsesOwnScreen(Account("coder")));

        await tools.ExecuteAsync("cu_begin", """{"reason":"test"}""", CancellationToken.None, researcher);
        await tools.ExecuteAsync("cu_key", """{"keys":"enter"}""", CancellationToken.None, researcher);
        await tools.ExecuteAsync("bash", """{"command":"personabot-browser"}""", CancellationToken.None, researcher);
        Assert.Contains("keys:enter", main.Input.Events);
        Assert.DoesNotContain("keys:enter", own.Input.Events);
        Assert.Contains("${DISPLAY:-:0}", shell.Scripts.Last());

        // Its instructions no longer give it a screen of its own while it is on the main display.
        var persona = DefaultPersonas.All.Single(p => p.Id == "researcher");
        Assert.DoesNotContain("You have a screen of your own", Ubuntu.BuildSystemPrompt(persona, DefaultPersonas.All, tools.UsesOwnScreen(researcher)));
        Assert.Contains("main display (:0)", GuestTools.MainDisplayMessage(onMain: true));

        // It may open windows on :0 while there, and not once it is back.
        Assert.Contains("xhost +si:localuser:researcher", researcher.MainDisplayAccessScript(allow: true));
        Assert.Contains("xhost -si:localuser:researcher", researcher.MainDisplayAccessScript(allow: false));

        Assert.True(tools.SetOnMainDisplay(researcher, onMain: false));
        Assert.True(tools.UsesOwnScreen(researcher));
        Assert.Contains("cu_begin", GuestTools.MainDisplayMessage(onMain: false));
        await tools.ExecuteAsync("cu_begin", """{"reason":"back"}""", CancellationToken.None, researcher);
        await tools.ExecuteAsync("cu_key", """{"keys":"tab"}""", CancellationToken.None, researcher);
        Assert.Contains("keys:tab", own.Input.Events);
    }

    [Fact]
    public async Task ABotsShellOpensWindowsOnItsOwnDisplay()
    {
        var (tools, _, _, shell, _) = Build();
        using var _d = tools;
        await tools.ExecuteAsync("bash", """{"command":"personabot-browser https://example.com"}""", CancellationToken.None, Account("researcher"));

        var script = Assert.Single(shell.Scripts);
        Assert.Contains("DISPLAY=:3 XAUTHORITY='\"'\"'/home/researcher/.personabot-vps-3.Xauthority'\"'\"'", script);
        Assert.DoesNotContain("${DISPLAY:-:0}", script);
    }

    [Fact]
    public async Task TheWebsiteTesterHasItsOwnUserAndScreenLikeTheOtherBots()
    {
        var (tools, main, own, shell, asked) = Build();
        using var _d = tools;
        var tester = Account("website-tester");
        Assert.Equal(("tester", GuestProfile.TesterUid, "/home/tester", false), (tester.User, tester.Uid, tester.Home, tester.IsDesktopUser));
        Assert.True(tools.UsesOwnScreen(tester));

        await tools.ExecuteAsync("cu_begin", """{"reason":"test"}""", CancellationToken.None, tester);
        await tools.ExecuteAsync("cu_key", """{"keys":"enter"}""", CancellationToken.None, tester);
        await tools.ExecuteAsync("bash", """{"command":"true"}""", CancellationToken.None, tester);

        Assert.Contains("keys:enter", own.Input.Events);
        Assert.DoesNotContain("keys:enter", main.Input.Events);
        Assert.All(asked, user => Assert.Equal("tester", user));
        Assert.Contains("DISPLAY=:3", shell.Scripts.Last());
    }

    [Fact]
    public void ABotWhoseIdIsTakenGetsAnotherRatherThanNoAccount()
    {
        var script = Account("coder").ProvisionScript();
        // Its own id when free; another from 2500 when something else (the person's account) already has it.
        Assert.Contains("if getent passwd 2003 >/dev/null 2>&1 || getent group 2003 >/dev/null 2>&1; then", script);
        Assert.Contains("useradd -m -d '/home/coder' -U -K UID_MIN=2500 -K UID_MAX=2999 -K GID_MIN=2500 -K GID_MAX=2999 -s /bin/bash coder", script);
        Assert.Contains("else useradd -m -d '/home/coder' -u 2003 -U -s /bin/bash coder; fi", script);
    }

    [Fact]
    public async Task ABotCanSwitchBetweenItsOwnScreenAndTheMainDisplay()
    {
        var (tools, _, _, _, _) = Build();
        using var _d = tools;
        var asked = new List<string>();
        tools.ScreenSwitcher = (account, own, reason, _) =>
        {
            asked.Add($"{account.User}:{(own ? "own" : "main")}:{reason}");
            return Task.FromResult(own ? "on your own screen" : "on the main display");
        };
        var researcher = Account("researcher");

        var toMain = await tools.ExecuteAsync(SwitchScreenTool.ToolId, """{"screen":"main","reason":"your Teams is there"}""", CancellationToken.None, researcher);
        var toOwn = await tools.ExecuteAsync(SwitchScreenTool.ToolId, """{"screen":"own"}""", CancellationToken.None, researcher);

        Assert.Equal(["researcher:main:your Teams is there", "researcher:own:"], asked);
        Assert.Equal("on the main display", toMain.Output);
        Assert.Equal("on your own screen", toOwn.Output);
        Assert.Contains(SwitchScreenTool.ToolId, tools.SchemasFor(guide: true).Keys);
        Assert.Contains(SwitchScreenTool.ToolId, tools.SchemasFor(guide: false).Keys);
        await Assert.ThrowsAsync<ArgumentException>(() => tools.ExecuteAsync(SwitchScreenTool.ToolId, """{"screen":"sideways"}""", CancellationToken.None, researcher));
    }

    [Fact]
    public async Task ABotWithoutAScreenOfItsOwnIsToldWhyItCantSwitch()
    {
        var (tools, _, _, _, _) = Build(ownScreens: false);
        using var _d = tools;
        var switched = false;
        tools.ScreenSwitcher = (_, _, _, _) => { switched = true; return Task.FromResult(""); };

        var noScreens = await tools.ExecuteAsync(SwitchScreenTool.ToolId, """{"screen":"own"}""", CancellationToken.None, Account("researcher"));

        Assert.False(switched);
        Assert.Contains("don't have screens of their own", noScreens.Output);
        Assert.Contains("cu_switch_screen", Ubuntu.BuildSystemPrompt(DefaultPersonas.All.Single(p => p.Id == "researcher"), DefaultPersonas.All, ownScreen: true));
    }

    [Theory]
    [InlineData("website-tester")]
    [InlineData("researcher")]
    public void ABotWithItsOwnScreenStaysThereUnlessInvitedOntoThePersons(string persona)
    {
        // 29 Nov 2026: allowed to move "when the job needs the other screen", and told the person watches display :0,
        // the Website Tester kept moving the person's view to the main display.
        var prompt = Ubuntu.BuildSystemPrompt(DefaultPersonas.All.Single(p => p.Id == persona), DefaultPersonas.All, ownScreen: true)
            .ReplaceLineEndings(" ");
        Assert.Contains("Always work on your own screen unless the person specifically invites you onto theirs", prompt);
        Assert.Contains("never move to the main display by yourself", prompt);
        Assert.Contains("go back to your own screen with screen=\"own\"", prompt);
        Assert.DoesNotContain("when the job needs the other screen", prompt);
        Assert.DoesNotContain("The desktop the person watches is display :0", prompt);
        Assert.Contains("The machine's main display is display :0", prompt);

        var tool = new SwitchScreenTool().Description;
        Assert.Contains("only when the person specifically invites you", tool);
        Assert.Contains("never move there by yourself", tool);
        Assert.DoesNotContain("something already open there", tool);
    }

    [Fact]
    public void TheTestersFirstAccountCopiesTheDesktopUsersFilesAndLoginsOnceAndLeavesTheOriginals()
    {
        var tester = Account("website-tester");
        Assert.True(tester.CarriesDesktopUser);
        Assert.True(tester.OnDisplay(2).CarriesDesktopUser);
        var script = tester.ProvisionScript();
        Assert.Contains("useradd -m -d '/home/tester' -u 2005 -U -s /bin/bash tester", script);
        Assert.Contains("if [ ! -e '/home/tester/.personabot/from-desktop-user' ] && [ -d '/home/personabot' ]; then", script);
        Assert.Contains("cp -a -n \"$item\" '/home/tester'/", script);
        Assert.Contains("cp -a -n '/home/personabot/.mozilla/firefox/personabot'/. '/home/tester/.mozilla/firefox/persona'/", script);
        Assert.Contains("chown -R tester:tester '/home/tester'", script);
        // Copies only: nothing of the desktop user's is moved or deleted.
        Assert.DoesNotContain("rm -rf", script);
        Assert.DoesNotContain("mv -f '/home/personabot", script);
        // The copy comes before the profile's own preferences are written, so a copied profile keeps its own.
        Assert.True(script.IndexOf("from-desktop-user", StringComparison.Ordinal) < script.IndexOf("user.js", StringComparison.Ordinal));

        Assert.False(Account("researcher").CarriesDesktopUser);

        // Where the desktop is the person's own account (machines installed after they made it), their files and
        // logins are theirs: nothing is copied to the Tester.
        var personal = GuestProfile.ForCloudMachine("Ubuntu", "x86-64", "Windows", emulated: false, desktopUser: "alex");
        var testerThere = GuestAccount.For(DefaultPersonas.All.Single(p => p.Id == "website-tester"), personal);
        Assert.Equal("tester", testerThere.User);
        Assert.False(testerThere.CarriesDesktopUser);
        Assert.DoesNotContain("from-desktop-user", testerThere.ProvisionScript());
        Assert.DoesNotContain("from-desktop-user", Account("researcher").ProvisionScript());
    }

    [Fact]
    public async Task WhereTheTesterIsTheDesktopsOwnUserItStaysOnTheMainDisplay()
    {
        var (tools, main, own, shell, asked) = Build();
        using var _d = tools;
        // The Mac's Debian guest, for one: no user of its own for the Tester there.
        var profile = new GuestProfile { MachineDescription = "A Debian test guest.", ReopenNote = "", AccountStyle = GuestAccountStyle.Debian, DesktopUser = "personabot", DesktopHome = "/home/personabot", DesktopBrowserProfile = "/home/personabot/.mozilla/firefox/personabot" };
        var tester = GuestAccount.For(DefaultPersonas.All.Single(p => p.Id == "website-tester"), profile);
        Assert.Equal("personabot", tester.User);
        Assert.True(tester.IsDesktopUser);
        Assert.False(tester.CarriesDesktopUser);
        Assert.False(tools.UsesOwnScreen(tester));

        await tools.ExecuteAsync("cu_begin", """{"reason":"test"}""", CancellationToken.None, tester);
        await tools.ExecuteAsync("cu_key", """{"keys":"enter"}""", CancellationToken.None, tester);
        await tools.ExecuteAsync("bash", """{"command":"true"}""", CancellationToken.None, tester);

        Assert.Contains("keys:enter", main.Input.Events);
        Assert.Empty(own.Input.Events);
        Assert.Empty(asked);
        Assert.Contains("${DISPLAY:-:0}", Assert.Single(shell.Scripts));
    }

    [Fact]
    public async Task WithoutOwnScreensEveryBotSharesTheMainDisplay()
    {
        var (tools, main, own, shell, _) = Build(ownScreens: false);
        using var _d = tools;
        var researcher = Account("researcher");
        Assert.False(tools.UsesOwnScreen(researcher));

        await tools.ExecuteAsync("cu_begin", """{"reason":"test"}""", CancellationToken.None, researcher);
        await tools.ExecuteAsync("cu_key", """{"keys":"enter"}""", CancellationToken.None, researcher);
        await tools.ExecuteAsync("bash", """{"command":"true"}""", CancellationToken.None, researcher);

        Assert.Contains("keys:enter", main.Input.Events);
        Assert.Empty(own.Input.Events);
        Assert.Contains("${DISPLAY:-:0}", Assert.Single(shell.Scripts));
    }

    [Fact]
    public async Task TheAppHearsWhenABotStartsWorkOnItsScreenAndWhereItPoints()
    {
        var (tools, _, own, _, _) = Build();
        using var _d = tools;
        var inUse = new List<string>();
        var clicks = new List<ScreenPoint>();
        tools.BotScreenInUse += (screen, account) => inUse.Add($"{account.User}:{screen.DisplayNumber}");
        tools.BotPointerClicked += (screen, point) => { Assert.Same(own, screen); clicks.Add(point); };
        var researcher = Account("researcher");

        await tools.ExecuteAsync("bash", """{"command":"true"}""", CancellationToken.None, researcher);
        await tools.ExecuteAsync("read", """{"path":"notes.txt"}""", CancellationToken.None, researcher);
        Assert.Equal(new[] { "researcher:3" }, inUse);

        await tools.ExecuteAsync("cu_begin", """{"reason":"test"}""", CancellationToken.None, researcher);
        Assert.Equal(new[] { "researcher:3", "researcher:3" }, inUse);

        await tools.ExecuteAsync("cu_click_at", """{"at":"screen 100,50"}""", CancellationToken.None, researcher);
        Assert.Equal(new ScreenPoint(100, 50), Assert.Single(clicks));
    }

    [Fact]
    public async Task ThePersonHavingControlStillStopsABotsInputOnItsOwnScreen()
    {
        var (tools, _, own, _, _) = Build();
        using var _d = tools;
        var researcher = Account("researcher");
        await tools.ExecuteAsync("cu_begin", """{"reason":"test"}""", CancellationToken.None, researcher);
        tools.PersonHasControl = true;

        var result = await tools.ExecuteAsync("cu_key", """{"keys":"enter"}""", CancellationToken.None, researcher);

        Assert.Equal(GuestTools.PersonHasControlMessage, result.Output);
        Assert.DoesNotContain("keys:enter", own.Input.Events);
    }

    [Fact]
    public void AnAccountOnADisplayKeepsEverythingElseAboutIt()
    {
        var account = Account("coder");
        var on = account.OnDisplay(2);
        Assert.Null(account.Display);
        Assert.Equal(2, on.Display);
        Assert.Equal((account.User, account.Uid, account.Home, account.DisplayName, account.BrowserProfile), (on.User, on.Uid, on.Home, on.DisplayName, on.BrowserProfile));
        Assert.Equal("/home/coder/.personabot-vps-2.Xauthority", on.DisplayAuthority(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => account.OnDisplay(0));
    }

    [Fact]
    public async Task TwoChatsOfOnePersonaRouteInputAndMainDisplayOverridesIndependently()
    {
        var main = new Screen(0);
        var first = new Screen(1);
        var second = new Screen(2);
        var shell = new Shell();
        using var tools = new GuestTools(new GuestComputer(main), shell)
        {
            OwnScreens = (account, _) => Task.FromResult<IBotScreen>(account.ChatId == "chat-a" ? first : second),
            ForegroundChatId = () => "chat-a"
        };
        var persona = Account("researcher");
        var token = CancellationToken.None;
        await Task.WhenAll(
            tools.ExecuteAsync("cu_begin", """{"reason":"A"}""", token, persona, "chat-a"),
            tools.ExecuteAsync("cu_begin", """{"reason":"B"}""", token, persona, "chat-b"));
        tools.PersonHasControl = true;
        await tools.ExecuteAsync("cu_key", """{"keys":"enter"}""", token, persona, "chat-b");
        Assert.Contains("keys:enter", second.Input.Events);
        Assert.Empty(first.Input.Events);
        Assert.Empty(main.Input.Events);

        tools.SetOnMainDisplay(persona.ForChat("chat-a"), true);
        Assert.False(tools.UsesOwnScreen(persona.ForChat("chat-a")));
        Assert.True(tools.UsesOwnScreen(persona.ForChat("chat-b")));
    }

    [Fact]
    public void AChatProfileStaysTheSameWhenItsDisplayNumberChanges()
    {
        var persona = Account("researcher");
        var a = persona.ForChat("chat-a").OnDisplay(1);
        var b = persona.ForChat("chat-b").OnDisplay(2);
        Assert.Equal(persona.Home, a.Home);
        Assert.Equal(a.Home, b.Home);
        Assert.Equal(a.BrowserProfile, a.OnDisplay(9).BrowserProfile);
        Assert.NotEqual(a.BrowserProfile, b.BrowserProfile);
        Assert.Contains(a.BrowserProfile, a.Wrap("personabot-browser"));
        Assert.Contains(b.BrowserProfile, b.Wrap("personabot-browser"));
    }

    [Fact]
    public void ABotWithItsOwnScreenIsToldSoAndADesktopsOwnUserIsNot()
    {
        var all = DefaultPersonas.All;
        var researcher = all.Single(p => p.Id == "researcher");
        var tester = all.Single(p => p.Id == "website-tester");

        var own = Ubuntu.BuildSystemPrompt(researcher, all, ownScreen: true);
        Assert.Contains("You have a screen of your own", own);
        Assert.Contains("each with its own Linux user, screen, chats and files", own);
        Assert.DoesNotContain("its one desktop", own);

        Assert.Contains("its one desktop", Ubuntu.BuildSystemPrompt(researcher, all));
        // The Website Tester has its own user on this machine, so its own screen too.
        var testerPrompt = Ubuntu.BuildSystemPrompt(tester, all, ownScreen: true);
        Assert.Contains("You have a screen of your own", testerPrompt);
        Assert.Contains("user tester, home folder /home/tester", testerPrompt);
        Assert.DoesNotContain("You are the desktop's own user", testerPrompt);
        // Where it is still the desktop's own user (Tiny Core), it is told the desktop is shared.
        var tinyCore = GuestProfile.QemuTinyCore.BuildSystemPrompt(tester, all, ownScreen: true);
        Assert.Contains("its one desktop", tinyCore);
        Assert.DoesNotContain("You have a screen of your own", tinyCore);
    }

    private sealed class Input : IGuestInput
    {
        public List<string> Events { get; } = [];
        public void MoveTo(ScreenPoint point) => Events.Add($"move:{point.X},{point.Y}");
        public void Button(MouseButton button, bool down) => Events.Add($"{button}:{down}");
        public void Wheel(bool positive, bool horizontal) { }
        public void PressKeys(string keys) => Events.Add("keys:" + keys);
        public void TypeText(string text, Func<bool>? shouldStop) => Events.Add("type:" + text);
    }

    private sealed class Screen(int number) : IBotScreen
    {
        public Input Input { get; } = new();
        public int DisplayNumber => number;
        public ScreenRect ScreenBounds => new(0, 0, 1280, 800);
        public Task<byte[]> CaptureAsync(CancellationToken token) => Task.FromResult(Blank.Value);
        public IGuestInput CreateInput() => Input;

        private static readonly Lazy<byte[]> Blank = new(() =>
        {
            using var bitmap = new SkiaSharp.SKBitmap(1280, 800);
            bitmap.Erase(SkiaSharp.SKColors.DarkSlateBlue);
            using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
            return image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray();
        });
    }

    private sealed class Shell : IGuestShell
    {
        public List<string> Scripts { get; } = [];
        public Task<string> ExecuteAsync(string script, CancellationToken token = default)
        {
            Scripts.Add(script);
            return Task.FromResult("Exit code: 0");
        }
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }
}
