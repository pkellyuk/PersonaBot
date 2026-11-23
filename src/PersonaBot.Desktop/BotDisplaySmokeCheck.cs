using Automaton.Core.Services.ComputerUse;
using SkiaSharp;

namespace PersonaBot;

/// <summary>
/// End-to-end check of bot displays (XMEETING.md §3) without the app's window or data:
/// <c>PersonaBot.exe --smoke-vps ubuntu-24.04 x86_64 &lt;folder&gt; [desktop]</c> installs the machine into the
/// folder if it isn't there, boots it, installs the display server and the desktop, starts a display each
/// for two bots, and checks the picture, pointer, buttons and typing of the first through the same screen
/// and input the tools use. Everything is logged to vps-smoke.log in the folder, with the screens as PNGs.
/// </summary>
public static class BotDisplaySmokeCheck
{
    public static async Task<int> RunAsync(string distribution, string architecture, string folder, string desktop = "gnome",
        bool parallelChatsOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distribution);
        ArgumentException.ThrowIfNullOrWhiteSpace(architecture);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        System.Diagnostics.Trace.WriteLine($"BotDisplaySmokeCheck.RunAsync enter: {distribution} {architecture} in {folder}, desktop {desktop}");
        Directory.CreateDirectory(folder);
        await using var log = new StreamWriter(Path.Combine(folder, "vps-smoke.log"), append: true) { AutoFlush = true };
        var last = "";
        void Write(string text)
        {
            if (text == last) return;
            last = text;
            log.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " " + text);
        }
        try
        {
            BotDisplays.Desktop(desktop);
            var entry = MachineCatalog.Find(distribution, architecture) ?? throw new ArgumentException($"{distribution}/{architecture} isn't in the catalogue.");
            var machine = new Machine
            {
                Id = $"{distribution}-{architecture}", Name = $"{entry.Name} · {MachineCatalog.ArchitectureName(architecture)}",
                Distribution = distribution, Architecture = architecture, Folder = Path.GetFullPath(folder)
            };
            var settings = new Settings { CpuCount = 4, MemoryMb = 6144, DiskGb = 20, Model = "unused-smoke-model", PlaySound = false };
            using var timeout = new CancellationTokenSource(TimeSpan.FromHours(5));
            var token = timeout.Token;
            Write($"Bot display smoke check of {machine.Name} in {machine.Folder}, desktop {desktop}");
            var platform = new WindowsPlatform();
            await platform.PrepareAsync(settings, machine, Write, token);
            await using var runtime = platform.CreateRuntime(settings, machine);
            if (runtime is not CloudRuntime cloud) throw new IOException("Bot displays need a Debian or Ubuntu machine.");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await runtime.StartAsync(settings, token);
            Write($"Booted in {watch.Elapsed:h\\:mm\\:ss}: {runtime.Description}");
            if (parallelChatsOnly)
            {
                var guest = platform.ProfileFor(machine);
                var tester = GuestAccount.For(DefaultPersonas.All.Single(p => p.Id == "website-tester"), guest);
                await CheckParallelChatsAsync(cloud, tester, Write, token);
                Write("SMOKE_CHAT_VNC_OK");
                return 0;
            }
            await platform.AfterStartAsync(runtime, settings, Write, token);

            watch.Restart();
            Write(await runtime.Shell.ExecuteAsync(BotDisplays.InstallScript(desktop), token));
            while (true)
            {
                var status = await runtime.Shell.ExecuteAsync(BotDisplays.InstallStatusScript, token);
                if (status.Contains(BotDisplays.FailedMarker, StringComparison.Ordinal)) throw new IOException("Installing the display packages failed: " + status);
                if (status.Contains(BotDisplays.InstalledMarker, StringComparison.Ordinal)) break;
                if (watch.Elapsed > TimeSpan.FromHours(2)) throw new IOException("Installing the display packages took over two hours: " + status);
                Write("Installing: " + status.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim());
                await Task.Delay(10000, token);
            }
            Write($"Packages ready after {watch.Elapsed:h\\:mm\\:ss}");

            var profile = platform.ProfileFor(machine);
            var size = new GuestResolution(1280, 800);
            var bots = new[] { "researcher", "coder" }.Select(id => GuestAccount.For(DefaultPersonas.All.Single(p => p.Id == id), profile)).ToArray();
            var screens = new List<BotDisplayScreen>();
            for (var i = 0; i < bots.Length; i++)
            {
                // The first bot's display is started directly (its account's first command creates its Linux user).
                // The second goes the way the app opens a screen: its user made and its number chosen for it.
                if (i == 0) Write($"As {bots[i].User}: " + (await new AccountShell(runtime.Shell, bots[i]).ExecuteAsync("whoami; pwd", token)).ReplaceLineEndings(" "));
                watch.Restart();
                var screen = i == 0
                    ? await cloud.StartBotDisplayAsync(bots[i], 1, size, desktop, token)
                    : (BotDisplayScreen)await cloud.OpenBotDisplayAsync(bots[i], Write, token);
                if (i > 0 && !ReferenceEquals(screen, await cloud.OpenBotDisplayAsync(bots[i], Write, token))) throw new IOException("Opening a bot's screen twice gave two screens.");
                screens.Add(screen);
                Write($"Display :{screen.Number} for {bots[i].User} started in {watch.Elapsed.TotalSeconds:0.0}s");
            }

            foreach (var screen in screens)
            {
                watch.Restart();
                var managed = false;
                while (watch.Elapsed < TimeSpan.FromMinutes(3) && !managed)
                {
                    managed = (await runtime.Shell.ExecuteAsync(BotDisplays.OnDisplay(screen.Account, screen.Number, "xprop -root _NET_SUPPORTING_WM_CHECK"), token)).Contains("window id", StringComparison.Ordinal);
                    if (!managed) await Task.Delay(1000, token);
                }
                Write($"Display :{screen.Number}: window manager {(managed ? "up" : "NOT up")} after {watch.Elapsed.TotalSeconds:0}s");
                Write((await runtime.Shell.ExecuteAsync($"tail -n 12 {BotDisplays.LogFolder}/{screen.Number}.log", token)).Trim());
                if (!managed) throw new IOException($"The desktop on display :{screen.Number} didn't start.");
            }
            // A desktop keeps drawing for a while after its window manager appears.
            await Task.Delay(15000, token);

            foreach (var screen in screens)
            {
                var png = await screen.CaptureAsync(token);
                await File.WriteAllBytesAsync(Path.Combine(folder, $"vps-{screen.Number}-{screen.Account.User}.png"), png, token);
                var colours = Colours(png);
                Write($"Display :{screen.Number}: {WindowsPlatform.PngSize(png)}, {colours} colours sampled; saved vps-{screen.Number}-{screen.Account.User}.png");
                if (colours < 8) throw new IOException($"Display :{screen.Number} is blank.");
            }

            await CheckInputAsync(runtime, screens[0], folder, Write, token);

            var frames = 0;
            using (var streaming = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                streaming.CancelAfter(TimeSpan.FromSeconds(4));
                try { await foreach (var _ in screens[0].StreamDisplayAsync(streaming.Token)) frames++; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            Write($"Live stream of display :1: {frames} frame(s) in 4s");
            if (frames < 1) throw new IOException("The live stream gave no frame.");

            Write((await runtime.Shell.ExecuteAsync("free -m | sed -n 2p; for u in tester researcher coder; do echo \"$u: $(ps -u $u -o rss= 2>/dev/null | awk '{s+=$1} END {printf \"%d MB in %d processes\", s/1024, NR}')\"; done; uptime", token)).Trim());
            var main = await runtime.CaptureAsync(token);
            await File.WriteAllBytesAsync(Path.Combine(folder, "vps-main.png"), main, token);
            Write($"Main display still captures: {WindowsPlatform.PngSize(main)}; saved vps-main.png");

            await CheckToolsAsync(cloud, bots[1], screens[1], folder, Write, token);
            await CheckTesterAsync(cloud, profile, Write, token);
            await CheckParallelChatsAsync(cloud, bots[0], Write, token);

            await cloud.StopBotDisplayAsync(2, token);
            await Task.Delay(1500, token);
            var left = (await runtime.Shell.ExecuteAsync("pgrep -a Xvnc | cut -c1-60", token)).Trim();
            Write("Display servers after stopping :2: " + left.ReplaceLineEndings(" | "));
            if (left.Contains("Xvnc :2 ", StringComparison.Ordinal)) throw new IOException("Display :2 didn't stop.");
            Write("SMOKE_VPS_OK");
            System.Diagnostics.Trace.WriteLine("BotDisplaySmokeCheck.RunAsync exit: passed");
            return 0;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"BotDisplaySmokeCheck.RunAsync exit: failed: {ex.GetType().Name}: {ex.Message}");
            Write("SMOKE_VPS_FAILED " + ex);
            return 1;
        }
    }

    /// <summary>The pointer, a click and typed text, through <see cref="GuestComputer"/> as the tools use it, checked from inside the guest.</summary>
    private static async Task CheckInputAsync(IGuestRuntime runtime, BotDisplayScreen screen, string folder, Action<string> write, CancellationToken token)
    {
        var account = screen.Account;
        System.Diagnostics.Trace.WriteLine($"BotDisplaySmokeCheck.CheckInputAsync enter: :{screen.Number} for {account.User}");
        string On(string command) => BotDisplays.OnDisplay(account, screen.Number, command);
        var computer = new GuestComputer(screen);

        await Task.Run(() => computer.MoveTo(new ScreenPoint(640, 400)), token);
        await Task.Delay(500, token);
        var pointer = await runtime.Shell.ExecuteAsync(On("xdotool getmouselocation"), token);
        write("Pointer after MoveTo(640,400): " + pointer.ReplaceLineEndings(" "));
        if (!pointer.Contains("x:640 y:400", StringComparison.Ordinal)) throw new IOException("The pointer didn't reach (640,400) on the bot's display.");

        // A terminal that saves the one line typed into it, started as the bot on its own display.
        var typed = $"{account.Home}/vps-typed.txt";
        var start = $"rm -f {typed}; setsid /usr/sbin/runuser -u {account.User} -- env HOME={account.Home} LANG=C.UTF-8 DISPLAY=:{screen.Number} XAUTHORITY={BotDisplays.Authority(account, screen.Number)} " +
            $"xterm -u8 -geometry 80x12+200+200 -T vps-smoke -e sh -c 'IFS= read -r line; printf \"%s\" \"$line\" > {typed}' >/dev/null 2>&1 < /dev/null &";
        await runtime.Shell.ExecuteAsync(start, token);
        var geometry = "";
        for (var attempt = 0; attempt < 40 && !geometry.Contains("WIDTH=", StringComparison.Ordinal); attempt++)
        {
            await Task.Delay(500, token);
            geometry = await runtime.Shell.ExecuteAsync(On("sh -c 'w=$(xdotool search --onlyvisible --name \"^vps-smoke$\" | head -1); test -n \"$w\" && xdotool getwindowgeometry --shell \"$w\"'"), token);
        }
        if (!geometry.Contains("WIDTH=", StringComparison.Ordinal)) throw new IOException("The test terminal didn't open on the bot's display: " + geometry);
        int Value(string name) => int.Parse(geometry.Split('\n').Single(l => l.StartsWith(name + "=", StringComparison.Ordinal)).Split('=')[1].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        var centre = new ScreenPoint(Value("X") + Value("WIDTH") / 2, Value("Y") + Value("HEIGHT") / 2);
        write($"Test terminal at {Value("X")},{Value("Y")} {Value("WIDTH")}x{Value("HEIGHT")}; clicking {centre.X},{centre.Y}");
        await Task.Delay(1000, token);
        await Task.Run(() => computer.Click(centre), token);
        await Task.Delay(500, token);
        const string text = "Hello Bot 42 £ € (ok)";
        await Task.Run(() => computer.TypeText(text), token);
        await Task.Delay(500, token);
        await File.WriteAllBytesAsync(Path.Combine(folder, "vps-1-typing.png"), await screen.CaptureAsync(token), token);
        await Task.Run(() => computer.PressKeys("enter"), token);
        await Task.Delay(1500, token);
        var saved = await runtime.Shell.ExecuteAsync($"cat {typed}; echo", token);
        write("Typed line as saved in the guest: " + saved.ReplaceLineEndings(" "));
        if (!saved.Contains(text, StringComparison.Ordinal)) throw new IOException($"The typed text didn't arrive intact (wanted \"{text}\").");
        System.Diagnostics.Trace.WriteLine($"BotDisplaySmokeCheck.CheckInputAsync exit: :{screen.Number} pointer, click and typing passed");
    }

    /// <summary>
    /// A bot's tools, as a chat runs them (<see cref="GuestTools"/> with the bot's account): its shell sees its own
    /// display, its browser and terminal open there, and its clicks land there, not on the main display.
    /// </summary>
    private static async Task CheckToolsAsync(CloudRuntime cloud, GuestAccount bot, BotDisplayScreen screen, string folder, Action<string> write, CancellationToken token)
    {
        System.Diagnostics.Trace.WriteLine($"BotDisplaySmokeCheck.CheckToolsAsync enter: {bot.User} on :{screen.Number}");
        using var tools = new GuestTools(new GuestComputer(cloud), cloud.Shell) { OwnScreens = (account, cancel) => cloud.OpenBotDisplayAsync(account, write, cancel) };
        if (!tools.UsesOwnScreen(bot)) throw new IOException($"{bot.User} should work on its own screen.");
        var inUse = 0;
        tools.BotScreenInUse += (used, _) => { if (ReferenceEquals(used, screen)) inUse++; };
        string On(string command) => BotDisplays.OnDisplay(bot, screen.Number, command);

        var shell = (await tools.ExecuteAsync("bash", """{"command":"echo display=$DISPLAY; personabot-browser about:blank"}""", token, bot)).Output ?? "";
        write($"{bot.User}'s bash: " + shell.ReplaceLineEndings(" "));
        if (!shell.Contains($"display=:{screen.Number}", StringComparison.Ordinal)) throw new IOException($"{bot.User}'s shell isn't on its own display.");

        var browser = "";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromMinutes(2) && !browser.Any(char.IsDigit))
        {
            await Task.Delay(1000, token);
            browser = (await cloud.Shell.ExecuteAsync(On("xdotool search --onlyvisible --class firefox | head -1"), token)).Split('\n')[0].Trim();
        }
        write($"{bot.User}'s Firefox on display :{screen.Number}: {(browser.Any(char.IsDigit) ? $"window {browser} after {watch.Elapsed.TotalSeconds:0}s" : "NOT there")}");
        if (!browser.Any(char.IsDigit)) throw new IOException($"{bot.User}'s Firefox didn't open on its own display.");
        var terminal = (await cloud.Shell.ExecuteAsync(On($"xdotool search --classname {BotTerminal.WindowName} | head -1"), token)).Split('\n')[0].Trim();
        write($"{bot.User}'s terminal window on display :{screen.Number}: {(terminal.Any(char.IsDigit) ? terminal : "NOT there")}");
        if (!terminal.Any(char.IsDigit)) throw new IOException($"{bot.User}'s terminal didn't open on its own display.");

        var mainBefore = (await cloud.Shell.ExecuteAsync("DISPLAY=:0 xdotool getmouselocation", token)).Split('\n')[0];
        await tools.ExecuteAsync("cu_begin", """{"reason":"smoke check"}""", token, bot);
        var click = await tools.ExecuteAsync("cu_click_at", """{"at":"700,450"}""", token, bot);
        write("cu_click_at: " + (click.Output ?? "").ReplaceLineEndings(" "));
        await Task.Delay(500, token);
        var pointer = await cloud.Shell.ExecuteAsync(On("xdotool getmouselocation"), token);
        var mainAfter = (await cloud.Shell.ExecuteAsync("DISPLAY=:0 xdotool getmouselocation", token)).Split('\n')[0];
        write($"{bot.User}'s pointer after cu_click_at 700,450: {pointer.Split('\n')[0]}; main display pointer {(mainBefore == mainAfter ? "unmoved" : "MOVED")}");
        if (!pointer.Contains("x:700 y:450", StringComparison.Ordinal)) throw new IOException("The bot's click didn't land on its own display.");
        if (mainBefore != mainAfter) throw new IOException("The bot's click moved the main display's pointer.");
        if (inUse < 2) throw new IOException("The app wasn't told the bot started work on its screen.");

        await Task.Delay(3000, token);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"vps-{screen.Number}-tools.png"), await screen.CaptureAsync(token), token);
        write($"Saved vps-{screen.Number}-tools.png");
        System.Diagnostics.Trace.WriteLine($"BotDisplaySmokeCheck.CheckToolsAsync exit: {bot.User}'s tools stayed on :{screen.Number} (in-use notices {inUse})");
    }

    /// <summary>
    /// The Website Tester has a Linux user of its own on this machine: making its account copies the desktop user's
    /// files and browser profile in, leaving the originals, and it gets a screen of its own.
    /// </summary>
    private static async Task CheckTesterAsync(CloudRuntime cloud, GuestProfile profile, Action<string> write, CancellationToken token)
    {
        System.Diagnostics.Trace.WriteLine($"BotDisplaySmokeCheck.CheckTesterAsync enter: {cloud.MachineId}");
        var tester = GuestAccount.For(DefaultPersonas.All.Single(p => p.Id == DefaultPersonas.WebsiteTesterId), profile);
        if (tester.User != "tester" || tester.IsDesktopUser) throw new IOException("The Website Tester should have its own Linux user on this machine.");
        var first = !(await cloud.Shell.ExecuteAsync($"test -e {tester.CarriedMarker} && echo CARRIED", token)).Contains("CARRIED", StringComparison.Ordinal);
        // Something of the desktop user's to find afterwards (only matters the first time on this machine).
        await cloud.Shell.ExecuteAsync($"echo evidence > {profile.DesktopHome}/vps-smoke-evidence.txt; chown {profile.DesktopUser}: {profile.DesktopHome}/vps-smoke-evidence.txt", token);
        var seen = await new AccountShell(cloud.Shell, tester).ExecuteAsync(
            "whoami; pwd; cat ~/vps-smoke-evidence.txt 2>&1; ls ~/.mozilla/firefox/persona 2>/dev/null | grep -c -e cookies.sqlite -e prefs.js; test -e ~/.mozilla/firefox/persona/lock && echo LOCK_COPIED; cat ~/.personabot/from-desktop-user", token);
        write($"Website Tester ({(first ? "first account on this machine" : "account already made")}): " + seen.ReplaceLineEndings(" | "));
        if (!seen.Contains("tester", StringComparison.Ordinal) || !seen.Contains("/home/tester", StringComparison.Ordinal)) throw new IOException("The Website Tester isn't running as its own user.");
        if (first && !seen.Contains("evidence", StringComparison.Ordinal)) throw new IOException("The desktop user's files weren't copied to the Website Tester.");
        if (seen.Contains("LOCK_COPIED", StringComparison.Ordinal)) throw new IOException("Firefox's profile lock was copied with the profile.");
        var originals = await cloud.Shell.ExecuteAsync($"cat {profile.DesktopHome}/vps-smoke-evidence.txt; test -e {profile.DesktopBrowserProfile}/prefs.js && echo ORIGINAL_PROFILE_KEPT", token);
        if (!originals.Contains("evidence", StringComparison.Ordinal) || !originals.Contains("ORIGINAL_PROFILE_KEPT", StringComparison.Ordinal)) throw new IOException("The desktop user's originals were disturbed: " + originals);
        var screen = (BotDisplayScreen)await cloud.OpenBotDisplayAsync(tester, write, token);
        write($"Website Tester's own screen: display :{screen.Number}; the desktop user's originals are untouched");
        await cloud.StopBotDisplayAsync(screen.Number, token);
        System.Diagnostics.Trace.WriteLine($"BotDisplaySmokeCheck.CheckTesterAsync exit: tester used :{screen.Number}, first account={first}");
    }

    private static async Task CheckParallelChatsAsync(CloudRuntime cloud, GuestAccount persona, Action<string> write, CancellationToken token)
    {
        var first = persona.ForChat("smoke-checkout-a");
        var second = persona.ForChat("smoke-checkout-b");
        var a = await cloud.OpenBotDisplayAsync(first, write, token);
        var b = await cloud.OpenBotDisplayAsync(second, write, token);
        if (a.DisplayNumber == b.DisplayNumber || !ReferenceEquals(a, cloud.FindBotDisplay(first)))
            throw new IOException("The same persona's two chats did not get independent displays.");
        first = first.OnDisplay(a.DisplayNumber);
        second = second.OnDisplay(b.DisplayNumber);
        if (first.Home != second.Home || first.BrowserProfile == second.BrowserProfile)
            throw new IOException("Each chat must have its own browser profile inside the same home.");
        try
        {
            const string file = "$HOME/.personabot/smoke-shared-home";
            await new AccountShell(cloud.Shell, first).ExecuteAsync($"echo SHARED_HOME > \"{file}\"; personabot-browser about:blank", token);
            var opened = await new AccountShell(cloud.Shell, second).ExecuteAsync($"cat \"{file}\"; personabot-browser about:blank", token);
            if (!opened.Contains("SHARED_HOME", StringComparison.Ordinal))
                throw new IOException("Files written by one chat were not visible to the other.");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            foreach (var account in new[] { first, second })
            {
                var command = BotDisplays.OnDisplay(account, account.Display!.Value,
                    "xdotool search --onlyvisible --class firefox >/dev/null && echo FIREFOX_READY");
                while (!(await cloud.Shell.ExecuteAsync(command, limit.Token)).Contains("FIREFOX_READY", StringComparison.Ordinal))
                    await Task.Delay(500, limit.Token);
                var profile = GuestShellText.Quote(account.BrowserProfile);
                var process = await cloud.Shell.ExecuteAsync($"ps -u {account.User} -o args= | grep -F -- {profile} | grep -v grep", limit.Token);
                if (!process.Contains("--profile " + account.BrowserProfile, StringComparison.Ordinal))
                    throw new IOException($"Firefox on display :{account.Display} did not use its chat's profile.");
            }
            write($"Same Linux user and home, two Firefox profiles running on displays :{a.DisplayNumber} and :{b.DisplayNumber}");
        }
        finally
        {
            await cloud.CloseBotDisplayAsync(first, token);
            await cloud.CloseBotDisplayAsync(second, token);
        }
    }

    private static int Colours(byte[] png)
    {
        using var bitmap = SKBitmap.Decode(png);
        var seen = new HashSet<SKColor>();
        for (var y = 0; y < bitmap.Height; y += 9)
            for (var x = 0; x < bitmap.Width; x += 9)
                seen.Add(bitmap.GetPixel(x, y));
        return seen.Count;
    }
}
