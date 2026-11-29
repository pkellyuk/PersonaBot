using System.Diagnostics;
using System.Text.Json;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot.Mac;

public static class MacSmokeCheck
{
    public static async Task<bool> RunAsync()
    {
        MacLog.Write("MacSmokeCheck.RunAsync enter");
        Directory.CreateDirectory(Settings.Root);
        using var log = new StreamWriter(Path.Combine(Settings.Root, "smoke.log")) { AutoFlush = true };
        var clock = Stopwatch.StartNew();
        void Report(string message)
        {
            log.WriteLine($"{clock.Elapsed.TotalSeconds:F1}s {message}");
            MacLog.Write("smoke: " + message);
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(40));
            var platform = new MacPlatform();
            var settings = new Settings { Model = "offline-fixture", QemuPath = MacPlatform.FindQemu(), CpuCount = 4, MemoryMb = 4096, DiskGb = 20 };
            var machine = new Machine { Id = Machine.OriginalId, Name = platform.OriginalMachine.Name, Distribution = platform.OriginalMachine.Distribution, Architecture = platform.OriginalMachine.Architecture, Folder = Settings.VmDirectory };
            await platform.PrepareAsync(settings, machine, Report, timeout.Token);
            await using var runtime = platform.CreateRuntime(settings, machine);
            await runtime.StartAsync(settings, timeout.Token);
            await platform.AfterStartAsync(runtime, settings, Report, timeout.Token);
            Report("VM desktop ready: " + platform.MachineSummary(runtime));
            var shell = await runtime.Shell.ExecuteAsync("echo PERSONABOT_SHELL_OK; uname -sm; id -u", timeout.Token);
            Require(shell.Contains("PERSONABOT_SHELL_OK") && shell.Contains("aarch64") && Success(shell), "ARM64 guest shell");
            var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell, runtime.TextRecognizer);
            using var session = tools.Session;
            await tools.ExecuteAsync("write", JsonSerializer.Serialize(new { path = GuestNames.DesktopHome + "/evidence/personabot-smoke.txt", content = "PERSONABOT_FILE_OK ✓" }), timeout.Token);
            var read = await tools.ExecuteAsync("read", JsonSerializer.Serialize(new { path = GuestNames.DesktopHome + "/evidence/personabot-smoke.txt" }), timeout.Token);
            Require(read.Output.Contains("PERSONABOT_FILE_OK ✓"), "guest read/write");
            Report("Shell and Unicode file round-trip passed");
            var boundary = await runtime.Shell.ExecuteAsync("test -z \"$(findmnt -rn -t 9p,virtiofs,cifs)\" && test ! -e /Users && test ! -e /Volumes", timeout.Token);
            Require(Success(boundary), "no host mount paths");
            var web = await runtime.Shell.ExecuteAsync("curl -fsSL --max-time 25 https://example.com | grep -o '<title>[^<]*</title>'", timeout.Token);
            Require(web.Contains("Example Domain") && Success(web), "public HTTPS");
            var computer = new GuestComputer(runtime);
            await tools.ExecuteAsync("cu_begin", "{\"reason\":\"Mac offline smoke test\"}", timeout.Token);
            var focus = await runtime.Shell.ExecuteAsync("window=$(xdotool search --onlyvisible --class firefox | head -n 1); test -n \"$window\" && xdotool windowactivate --sync \"$window\" && xdotool getactivewindow getwindowname", timeout.Token);
            Require(Success(focus), "focus Firefox");
            Report("Firefox window focused: " + focus.Split('\n')[0].Trim());
            computer.PressKeys("ctrl+l");
            computer.TypeText("https://example.com\n");
            var title = "";
            for (var attempt = 0; attempt < 60; attempt++)
            {
                await Task.Delay(1000, timeout.Token);
                title = await runtime.Shell.ExecuteAsync("xdotool getactivewindow getwindowname", timeout.Token);
                if (title.Contains("Example Domain", StringComparison.Ordinal))
                {
                    break;
                }
            }
            if (!title.Contains("Example Domain", StringComparison.Ordinal))
            {
                var diagnosticFrame = await runtime.CaptureAsync(timeout.Token);
                await File.WriteAllBytesAsync(Path.Combine(Settings.Root, "navigation-timeout.png"), diagnosticFrame, timeout.Token);
                Report("Firefox navigation timed out; active window title: " + title.Split('\n')[0].Trim());
            }
            Require(title.Contains("Example Domain"), "typed URL and Firefox title");
            await Task.Delay(1500, timeout.Token);
            var frame = await runtime.CaptureAsync(timeout.Token);
            await File.WriteAllBytesAsync(Path.Combine(Settings.Root, "guest-desktop.png"), frame, timeout.Token);
            var grid = await tools.ExecuteAsync("cu_grid", "{}", timeout.Token);
            Require(grid.Attachments.Count > 0, "computer-use grid image");
            Report("Firefox navigation, capture and grid passed");
            var text = await tools.ExecuteAsync("cu_find_text", "{\"text\":\"documentation\"}", timeout.Token);
            Require(text.Output.Contains("T1"), "guest Tesseract text finding");
            Report("Guest OCR passed");
            // Independent X11 pointer queries validate QMP absolute coordinates at every corner.
            foreach (var point in new[] { new ScreenPoint(0, 0), new ScreenPoint(1279, 0), new ScreenPoint(1279, 799), new ScreenPoint(0, 799) })
            {
                computer.MoveTo(point);
                await Task.Delay(150, timeout.Token);
                var position = await runtime.Shell.ExecuteAsync("xdotool getmouselocation --shell", timeout.Token);
                Require(position.Split('\n').Any(line => line.TrimEnd('\r') == "X=" + point.X)
                    && position.Split('\n').Any(line => line.TrimEnd('\r') == "Y=" + point.Y), "absolute pointer corner");
            }
            using var chat = new TestingChat(settings, tools, new SmokeFixtureProvider(), platform.Profile);
            await chat.RunAsync("Inspect the guest and run the offline fixture.", (role, message) => Report(role + ": " + message), timeout.Token);
            Report("Offline provider tool/image loop passed");
            Report("SMOKE_PASS");
            return true;
        }
        catch (Exception ex)
        {
            Report("SMOKE_FAIL " + ex);
            return false;
        }
        finally
        {
            MacLog.Write("MacSmokeCheck.RunAsync exit");
        }
    }

    private static bool Success(string output) => output.TrimEnd().EndsWith("Exit code: 0", StringComparison.Ordinal);

    private static void Require(bool condition, string label)
    {
        if (!condition)
        {
            throw new IOException("Smoke check failed: " + label);
        }
    }
}
