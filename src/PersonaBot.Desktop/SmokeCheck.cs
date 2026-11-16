using System.Text.Json;

namespace PersonaBot;

public static class SmokeCheck
{
    public static async Task RunAsync()
    {
        System.Diagnostics.Trace.WriteLine($"SmokeCheck.RunAsync enter: {Settings.Root}");
        Directory.CreateDirectory(Settings.Root);
        using var log = new StreamWriter(Path.Combine(Settings.Root, "smoke.log")) { AutoFlush = true };
        void Write(string text) { log.WriteLine(DateTime.UtcNow.ToString("O") + " " + text); }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
            var settings = new Settings { CpuCount = 4, MemoryMb = 4096, DiskGb = 10, Model = "unused-smoke-model" };
            settings.Validate();
            await VmImage.PrepareAsync(settings, Write, timeout.Token);
            await using var vm = new QemuRuntime(Settings.VmDirectory);
            await vm.StartAsync(settings, timeout.Token);
            await GuestDesktop.EnsureAsync(vm.Shell, Write, timeout.Token);
            Write("VM started; CPUs=" + (await vm.Qmp.ExecuteAsync("query-cpus-fast", null, timeout.Token)).GetArrayLength());
            var shell = await vm.Shell.ExecuteAsync("echo PERSONABOT_SERIAL_OK; uname -s; df -h /mnt/sda1", timeout.Token);
            Write(shell);
            if (!shell.Contains("PERSONABOT_SERIAL_OK") || !shell.Contains("Linux")) throw new IOException("Guest shell validation failed.");
            var tools = new GuestTools(new GuestComputer(vm), vm.Shell);
            using var session = tools.Session;
            await tools.ExecuteAsync("write", JsonSerializer.Serialize(new { path = "/home/tc/personabot-smoke.txt", content = "PERSONABOT_FILE_OK" }), timeout.Token);
            var read = await tools.ExecuteAsync("read", "{\"path\":\"/home/tc/personabot-smoke.txt\"}", timeout.Token);
            if (!read.Output.Contains("PERSONABOT_FILE_OK")) throw new IOException("Guest file validation failed.");
            Write("Guest read/write passed");
            await tools.ExecuteAsync("cu_begin", "{\"reason\":\"Check guest-only screenshot\"}", timeout.Token);
            var grid = await tools.ExecuteAsync("cu_grid", "{}", timeout.Token);
            if (grid.Attachments.Count == 0) throw new IOException("Grid did not return an image.");
            Write("Automaton guest grid returned image");
            var web = await vm.Shell.ExecuteAsync("wget -T 15 -qO- http://example.com", timeout.Token);
            Write("Public web: " + web[..Math.Min(500, web.Length)]);
            if (!web.Contains("Example Domain")) throw new IOException("Public website could not load through QEMU NAT.");
            await GuestBrowser.EnsureAsync(vm.Shell, Write, timeout.Token);
            Write("Firefox installed and launch requested");
            using var chat = new TestingChat(settings, tools, new SmokeFixtureProvider());
            await chat.RunAsync("Check the guest screen and run the fixture shell command.", (role, text) => Write(role + ": " + text), timeout.Token);
            Write("SMOKE_PASS");
            System.Diagnostics.Trace.WriteLine("SmokeCheck.RunAsync exit: passed");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"SmokeCheck.RunAsync exit: failed: {ex.GetType().Name}: {ex.Message}");
            Write("SMOKE_FAIL " + ex);
            Environment.ExitCode = 1;
        }
    }
}
