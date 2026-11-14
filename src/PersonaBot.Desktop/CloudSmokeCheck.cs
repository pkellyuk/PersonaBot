namespace PersonaBot;

/// <summary>
/// End-to-end check of a Debian or Ubuntu machine without the app's window or data:
/// <c>PersonaBot.exe --smoke-cloud ubuntu-24.04 x86_64 &lt;folder&gt;</c> installs it into the folder, boots it
/// (first boot sets up the desktop), checks the desktop, a persona account and the screen, then shuts it
/// down cleanly. Everything is logged to smoke.log in the folder.
/// </summary>
public static class CloudSmokeCheck
{
    public static async Task<int> RunAsync(string distribution, string architecture, string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distribution);
        ArgumentException.ThrowIfNullOrWhiteSpace(architecture);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        Directory.CreateDirectory(folder);
        await using var log = new StreamWriter(Path.Combine(folder, "smoke.log"), append: true) { AutoFlush = true };
        var last = "";
        void Write(string text)
        {
            if (text == last) return;
            last = text;
            log.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " " + text);
        }
        try
        {
            var entry = MachineCatalog.Find(distribution, architecture) ?? throw new ArgumentException($"{distribution}/{architecture} isn't in the catalogue.");
            var machine = new Machine
            {
                Id = $"{distribution}-{architecture}", Name = $"{entry.Name} · {MachineCatalog.ArchitectureName(architecture)}",
                Distribution = distribution, Architecture = architecture, Folder = Path.GetFullPath(folder), ScreenWidth = 1600, ScreenHeight = 900
            };
            var settings = new Settings { CpuCount = 4, MemoryMb = 3072, DiskGb = 20, Model = "unused-smoke-model" };
            using var timeout = new CancellationTokenSource(TimeSpan.FromHours(5));
            Write($"Smoke check of {machine.Name} in {machine.Folder}");
            var platform = new WindowsPlatform();
            Write("Can run: " + (platform.CannotRun(machine) ?? "yes"));
            await platform.PrepareAsync(settings, machine, Write, timeout.Token);
            await using var runtime = platform.CreateRuntime(settings, machine);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await runtime.StartAsync(settings, timeout.Token);
            Write($"Booted in {watch.Elapsed:h\\:mm\\:ss}");
            await platform.AfterStartAsync(runtime, settings, Write, timeout.Token);
            Write("Desktop ready: " + platform.MachineSummary(runtime));
            Write(await runtime.Shell.ExecuteAsync(". /etc/os-release; echo \"$PRETTY_NAME $(uname -m) $(uname -r)\"; xrandr --query | grep '\\*'; command -v firefox-esr firefox xterm sudo", timeout.Token));
            var profile = platform.ProfileFor(machine);
            var researcher = GuestAccount.For(DefaultPersonas.All.Single(p => p.Id == "researcher"), profile);
            Write("As researcher: " + await new AccountShell(runtime.Shell, researcher).ExecuteAsync("whoami; pwd; sudo -n -l | tail -2", timeout.Token));
            var png = await runtime.CaptureAsync(timeout.Token);
            await File.WriteAllBytesAsync(Path.Combine(folder, "smoke-screen.png"), png, timeout.Token);
            Write($"Screen {WindowsPlatform.PngSize(png)}; saved smoke-screen.png");
            Write("SMOKE_CLOUD_OK");
            return 0;
        }
        catch (Exception ex)
        {
            Write("SMOKE_CLOUD_FAILED " + ex);
            return 1;
        }
    }
}
