using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text;
using System.Runtime.InteropServices;

internal static class ProcessFixture
{
    [DllImport("libc", SetLastError = true)] private static extern int setsid();
    internal static async Task RunAsync(string[] args)
    {
        var mode = args[0]; var record = args[1];
        if (OperatingSystem.IsLinux() && mode == "detached-child" && setsid() < 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        await LogAsync(record, Environment.ProcessId, mode);
        if (mode == "normal") { Console.WriteLine("α+😀 stdout"); Console.Error.WriteLine("α+😀 stderr"); return; }
        if (mode == "flood") { Console.Write(new string('x', 200000) + "END"); Console.Error.Write(new string('y', 200000) + "END"); return; }
        if (mode is "tree" or "parent-exit" or "early-parent-exit" or "detached-parent-exit")
        {
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { typeof(ProcessFixture).Assembly.Location, "process", mode == "detached-parent-exit" ? "detached-child" : "child", record }) start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            if (mode == "early-parent-exit")
            {
                await LogAsync(record, child.Id, "spawned-child");
                return;
            }
            var until = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < until)
            {
                try
                {
                    using var file = new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(file); if (reader.ReadToEnd().Count(c => c == '\n') >= 2) break;
                }
                catch (IOException) { }
                await Task.Delay(10);
            }
            if (mode is "parent-exit" or "detached-parent-exit") return;
        }
        await Task.Delay(Timeout.InfiniteTimeSpan);
    }

    private static async Task LogAsync(string path, int pid, string method)
    {
        FileStream file;
        for (var attempt = 0; ; attempt++)
        {
            try { file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read); break; }
            catch (IOException) when (attempt < 100) { await Task.Delay(5); }
        }
        await using (file)
            await file.WriteAsync(Encoding.UTF8.GetBytes(new JsonObject { ["pid"] = pid, ["method"] = method }.ToJsonString() + "\n"));
    }
}
