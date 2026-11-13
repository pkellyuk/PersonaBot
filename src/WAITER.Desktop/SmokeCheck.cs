using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Streaming;

namespace Waiter;

public static class SmokeCheck
{
    public static async Task RunAsync()
    {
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
            var shell = await vm.Shell.ExecuteAsync("echo WAITER_SERIAL_OK; uname -s; df -h /mnt/sda1", timeout.Token);
            Write(shell);
            if (!shell.Contains("WAITER_SERIAL_OK") || !shell.Contains("Linux")) throw new IOException("Guest shell validation failed.");
            var tools = new GuestTools(new GuestComputer(vm), vm.Shell);
            using var session = tools.Session;
            await tools.ExecuteAsync("write", JsonSerializer.Serialize(new { path = "/home/tc/waiter-smoke.txt", content = "WAITER_FILE_OK" }), timeout.Token);
            var read = await tools.ExecuteAsync("read", "{\"path\":\"/home/tc/waiter-smoke.txt\"}", timeout.Token);
            if (!read.Output.Contains("WAITER_FILE_OK")) throw new IOException("Guest file validation failed.");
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
            using var chat = new TestingChat(settings, tools, new FixtureProvider());
            await chat.RunAsync("Check the guest screen and run the fixture shell command.", (role, text) => Write(role + ": " + text), timeout.Token);
            Write("SMOKE_PASS");
        }
        catch (Exception ex) { Write("SMOKE_FAIL " + ex); Environment.ExitCode = 1; }
    }
    private sealed class FixtureProvider : IAIProvider
    {
        public string Id => "offline-fixture";
        private bool _called;
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            if (tools.ContainsKey("powershell") || tools.ContainsKey("remote")) throw new IOException("Host tools were exposed.");
            if (!_called)
            {
                _called = true;
                return Task.FromResult(new AIResponse { ToolCalls = [
                    new() { Id = "fixture-screen", Tool = "cu_grid", Arguments = "{}" },
                    new() { Id = "fixture-shell", Tool = "bash", Arguments = "{\"command\":\"echo WAITER_MODEL_TOOL_LOOP_OK\"}" }] });
            }
            if (!messages.Any(m => m.Attachments.Count > 0) || !messages.Any(m => m.Role == "tool" && m.Content.Contains("WAITER_MODEL_TOOL_LOOP_OK")))
                throw new IOException("The provider did not receive the guest image and tool result.");
            return Task.FromResult(new AIResponse { Text = "Offline provider fixture passed: guest tool calls and image feedback are working." });
        }
    }
}
