using System.Diagnostics;
using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;

internal static class Probes
{
    internal static void Script(string workspace, bool cancel)
    {
        var host = new CliProcessHost();
        try
        {
            var tool = new CliCSharpScriptTool(host, new ToolRegistry()); using var stop = new CancellationTokenSource();
            var context = new ToolContext { Directory = workspace, Worktree = workspace, SessionId = "offline-soak-script", ConversationStateId = "offline-soak-script", CancellationToken = stop.Token,
                AskPermissionWithCancellationCallback = (_, token) => { token.ThrowIfCancellationRequested(); return Task.CompletedTask; } };
            var marker = Path.Combine(workspace, "active.pid"); if (File.Exists(marker)) File.Delete(marker);
            var script = cancel ? "File.WriteAllText(\"active.pid\", Environment.ProcessId.ToString()); while(true) {}" : "return new { pid = Environment.ProcessId, answer = 42 };";
            var running = tool.ExecuteAsync(JsonSerializer.Serialize(new { script, timeoutMs = 15000, noTimeout = cancel }), context);
            int pid;
            if (cancel)
            {
                var watch = Stopwatch.StartNew();
                while (!File.Exists(marker))
                {
                    if (running.IsCompleted) { running.GetAwaiter().GetResult(); throw new Exception("Cancellation worker exited before its marker."); }
                    if (watch.Elapsed > TimeSpan.FromSeconds(20)) throw new Exception("Cancellation worker startup timed out.");
                    Thread.Sleep(10);
                }
                // Wait for the complete marker; file creation can precede its bytes.
                pid = 0;
                while (pid <= 0)
                {
                    try { if (int.TryParse(File.ReadAllText(marker), out var saved) && saved > 0) pid = saved; }
                    catch (IOException) { /* The writer can still own its just-created file. */ }
                    if (pid > 0) break;
                    if (running.IsCompleted) { running.GetAwaiter().GetResult(); throw new Exception("Worker ended with an incomplete marker."); }
                    if (watch.Elapsed > TimeSpan.FromSeconds(20)) throw new Exception("Incomplete worker marker.");
                    Thread.Sleep(10);
                }
                stop.Cancel();
                try { running.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult(); throw new Exception("Noncooperative worker ignored cancellation."); }
                catch (OperationCanceledException) { }
                File.Delete(marker);
            }
            else
            {
                var result = running.WaitAsync(TimeSpan.FromSeconds(25)).GetAwaiter().GetResult(); using var payload = JsonDocument.Parse(result.Output);
                if (!payload.RootElement.GetProperty("success").GetBoolean()) throw new Exception("Fixed script failed: " + result.Output);
                using var value = JsonDocument.Parse(payload.RootElement.GetProperty("returnValue").GetString()!);
                pid = value.RootElement.GetProperty("pid").GetInt32();
                if (value.RootElement.GetProperty("answer").GetInt32() != 42) throw new Exception("Fixed script result changed.");
            }
            try { using var process = Process.GetProcessById(pid); if (!process.HasExited) throw new Exception("Owned script worker survived completion."); }
            catch (ArgumentException) { }
        }
        finally { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    internal sealed record Child(int ProcessId, string Name);
    internal static Child[] Children()
    {
        var windows = OperatingSystem.IsWindows();
        var start = new ProcessStartInfo(windows ? "pwsh" : "ps") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (windows)
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "@(Get-CimInstance Win32_Process -Filter 'ParentProcessId=" + Environment.ProcessId + "' | Select-Object ProcessId,Name) | ConvertTo-Json -AsArray -Compress" }) start.ArgumentList.Add(arg);
        else foreach (var arg in new[] { "--ppid", Environment.ProcessId.ToString(), "-o", "pid=,comm=" }) start.ArgumentList.Add(arg);
        using var query = Process.Start(start)!; var output = query.StandardOutput.ReadToEndAsync(); var error = query.StandardError.ReadToEndAsync();
        if (!query.WaitForExit(15000)) { query.Kill(true); query.WaitForExit(); throw new Exception("Child-process measurement timed out."); }
        if (query.ExitCode != 0) throw new Exception("Child-process measurement failed: " + error.GetAwaiter().GetResult());
        var text = output.GetAwaiter().GetResult();
        var children = windows ? JsonSerializer.Deserialize<Child[]>(text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!
            : text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(line => { var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries); return new Child(int.Parse(parts[0]), parts[1]); }).ToArray();
        return children.Where(child => child.ProcessId != query.Id).ToArray();
    }
}
