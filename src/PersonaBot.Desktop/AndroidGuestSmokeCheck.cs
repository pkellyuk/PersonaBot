namespace PersonaBot;

internal static class AndroidGuestSmokeCheck
{
    internal static async Task<int> RunAsync(string folder)
    {
        System.Diagnostics.Trace.WriteLine($"AndroidGuestSmokeCheck.RunAsync enter: {folder}");
        Directory.CreateDirectory(folder);
        await using var log = new StreamWriter(Path.Combine(folder, "android-smoke.log"), append: true) { AutoFlush = true };
        void Report(string text) => log.WriteLine($"{DateTimeOffset.Now:O} {text}");
        try
        {
            using var lease = MachineLease.Acquire(folder);
            var machine = new Machine { Id = "android-16-aarch64", Name = "Android 16 ARM64", Distribution = "android-16", Architecture = "aarch64", Folder = Path.GetFullPath(folder) };
            var settings = new Settings { CpuCount = 4, MemoryMb = 4096 };
            using var timeout = new CancellationTokenSource(TimeSpan.FromHours(1));
            var platform = new WindowsPlatform();
            await platform.PrepareAsync(settings, machine, Report, timeout.Token);
            await using var runtime = platform.CreateRuntime(settings, machine);
            await runtime.StartAsync(settings, timeout.Token);
            await platform.AfterStartAsync(runtime, settings, Report, timeout.Token);
            Report(await runtime.Shell.ExecuteAsync("getprop ro.build.version.release; uname -m; getprop sys.boot_completed; id", timeout.Token));
            var account = GuestAccount.For(DefaultPersonas.All[0], GuestProfile.AndroidGuest);
            Report(await new AccountShell(runtime.Shell, account).ExecuteAsync("printf 'android-smoke-ok\\n' > smoke.txt; cat smoke.txt; pwd", timeout.Token));
            await File.WriteAllBytesAsync(Path.Combine(folder, "android-screen.png"), await runtime.CaptureAsync(timeout.Token), timeout.Token);
            // Input must reach this Android VM, not another machine or a global ADB target.
            runtime.CreateInput().PressKeys("home");
            Report("SMOKE_ANDROID_OK");
            System.Diagnostics.Trace.WriteLine("AndroidGuestSmokeCheck.RunAsync exit: passed");
            return 0;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"AndroidGuestSmokeCheck.RunAsync exit: failed: {ex.GetType().Name}: {ex.Message}");
            Report("SMOKE_ANDROID_FAILED " + ex);
            return 1;
        }
    }
}
