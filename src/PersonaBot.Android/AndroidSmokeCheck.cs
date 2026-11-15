using System.Text.Json;
using PersonaBot.Android.Proot;

namespace PersonaBot.Android;

/// <summary>
/// The Android equivalent of PersonaBot.exe --smoke-vm (ANDROID.md §8 item 2): installs the guest if
/// needed, then checks the shell, read/write, the grid tool, typed input and Unicode, text finding
/// with Tesseract, public web access, the boundary, and a scripted provider run. Started with
///   adb shell am start -n com.personabot.app/com.personabot.app.MainActivity --ez smoke true
/// and reported to logcat (tag PersonaBot) and files/smoke.log, ending in SMOKE_PASS or SMOKE_FAIL.
/// </summary>
public static class AndroidSmokeCheck
{
    public static async Task<bool> RunAsync(AndroidPlatform platform, Action<string> report)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(report);
        var logPath = Path.Combine(platform.Host.LinuxDirectory, "..", "smoke.log");
        await using var log = new StreamWriter(logPath) { AutoFlush = true };
        void Write(string text)
        {
            var line = DateTime.UtcNow.ToString("O") + " " + text;
            log.WriteLine(line);
            PersonaBotLog.Info("smoke: " + text);
            report(text);
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(60));
            var settings = new Settings { Model = "unused-smoke-model" };
            var machine = new Machine { Id = Machine.OriginalId, Name = platform.OriginalMachine.Name, Distribution = platform.OriginalMachine.Distribution, Architecture = platform.OriginalMachine.Architecture, Folder = Settings.VmDirectory };
            await platform.PrepareAsync(settings, machine, Write, timeout.Token);
            Write("Guest installed");
            await using var runtime = platform.CreateRuntime(settings, machine);
            await runtime.StartAsync(settings, timeout.Token);
            Write("Desktop started: " + platform.MachineSummary(runtime));

            var shell = await runtime.Shell.ExecuteAsync("echo PERSONABOT_SHELL_OK; uname -sm; id -u; . /etc/os-release; echo $PRETTY_NAME", timeout.Token);
            Write(shell);
            Require(shell.Contains("PERSONABOT_SHELL_OK") && shell.Contains("Linux") && shell.EndsWith("Exit code: 0"), "guest shell");

            var boundary = await runtime.Shell.ExecuteAsync("ls /sdcard /storage/emulated/0 2>&1; ls /data/data 2>&1 | head -3; cat /proc/self/status | grep -i ^uid", timeout.Token);
            Write("Boundary: " + boundary);
            Require(!boundary.Contains("DCIM") && !boundary.Contains("Download"), "shared storage must not be visible");

            var computer = new GuestComputer(runtime);
            var tools = new GuestTools(computer, runtime.Shell, runtime.TextRecognizer);
            using var session = tools.Session;
            await tools.ExecuteAsync("write", JsonSerializer.Serialize(new { path = "/root/personabot-smoke.txt", content = "PERSONABOT_FILE_OK ✓" }), timeout.Token);
            var read = await tools.ExecuteAsync("read", "{\"path\":\"/root/personabot-smoke.txt\"}", timeout.Token);
            Require(read.Output.Contains("PERSONABOT_FILE_OK ✓"), "guest read/write");
            Write("Guest read/write passed");

            var web = await runtime.Shell.ExecuteAsync("curl -s -m 20 https://example.com | grep -o '<title>.*</title>'", timeout.Token);
            Write("Public web: " + web);
            Require(web.Contains("Example Domain"), "public website through the device network");

            await tools.ExecuteAsync("cu_begin", "{\"reason\":\"Android smoke check\"}", timeout.Token);
            // Firefox's first window takes a while under proot; typing before it exists goes nowhere.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var window = "";
            while (clock.Elapsed < TimeSpan.FromMinutes(4) && !window.Contains("WINDOW_OK"))
            {
                window = await runtime.Shell.ExecuteAsync("w=$(xdotool search --onlyvisible --class firefox | head -1) && test -n \"$w\" && xdotool windowactivate --sync $w && echo WINDOW_OK", timeout.Token);
                if (!window.Contains("WINDOW_OK"))
                {
                    await Task.Delay(2000, timeout.Token);
                }
            }
            Write($"Firefox window after {clock.Elapsed.TotalSeconds:0}s: {window.Contains("WINDOW_OK")}");
            Require(window.Contains("WINDOW_OK"), "Firefox window");
            await Task.Delay(3000, timeout.Token);
            computer.Click(new Automaton.Core.Services.ComputerUse.ScreenPoint(640, 400));
            computer.PressKeys("ctrl+l");
            await Task.Delay(1000, timeout.Token);
            computer.TypeText("https://example.com\n");
            var title = "";
            for (var i = 0; i < 60 && !title.Contains("Example Domain"); i++)
            {
                await Task.Delay(1000, timeout.Token);
                title = await runtime.Shell.ExecuteAsync("DISPLAY=:0 xdotool getactivewindow getwindowname", timeout.Token);
            }
            Write("Firefox title: " + title);
            if (!title.Contains("Example Domain"))
            {
                var windows = await runtime.Shell.ExecuteAsync("for w in $(xdotool search --onlyvisible --name .); do echo \"$w $(xdotool getwindowname $w)\"; done; xdotool getactivewindow getwindowname; xdotool getmouselocation", timeout.Token);
                Write("Windows: " + windows);
                var shot = await runtime.CaptureAsync(timeout.Token);
                await File.WriteAllBytesAsync(Path.Combine(platform.Host.LinuxDirectory, "..", "smoke-fail.png"), shot, timeout.Token);
                Write("Saved smoke-fail.png");
            }
            Require(title.Contains("Example Domain"), "Firefox navigation by typed input");

            var grid = await tools.ExecuteAsync("cu_grid", "{}", timeout.Token);
            Require(grid.Attachments.Count > 0, "grid image");
            Write($"Grid returned an image: {grid.Attachments[0].ContentType}, {grid.Attachments[0].Content.Length} base64 chars");

            var found = await tools.ExecuteAsync("cu_find_text", "{\"text\":\"documentation\"}", timeout.Token);
            Write("cu_find_text: " + found.Output[..Math.Min(400, found.Output.Length)]);
            Require(found.Output.Contains("T1"), "text finding with Tesseract");

            using var chat = new TestingChat(settings, tools, new SmokeFixtureProvider(), GuestProfile.AndroidProot);
            await chat.RunAsync("Check the guest screen and run the fixture shell command.", (role, text) => Write(role + ": " + text[..Math.Min(300, text.Length)]), timeout.Token);
            Write("SMOKE_PASS");
            return true;
        }
        catch (Exception ex)
        {
            Write("SMOKE_FAIL " + ex);
            return false;
        }
    }

    private static void Require(bool condition, string what)
    {
        if (!condition)
        {
            throw new IOException("Smoke check failed: " + what);
        }
    }
}
