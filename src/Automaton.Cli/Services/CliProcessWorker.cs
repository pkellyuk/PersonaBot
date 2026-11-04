using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Automaton.Cli.Services;

/// <summary>The Windows broker cannot launch a target until its parent assigns its private job and releases stdin.</summary>
internal static class CliProcessWorker
{
    internal const string Argument = "--cli-process-worker-v1";
    private const int Maximum = 1_000_000;
    internal sealed record Request(string FileName, string Arguments, string[] ArgumentList, string Directory, Dictionary<string, string?> Environment);
    internal static (ProcessStartInfo Start, string Payload) Prepare(ProcessStartInfo target, string? cleanupPipe = null)
    {
        var request = new Request(target.FileName, target.Arguments, target.ArgumentList.ToArray(), target.WorkingDirectory, new(target.Environment));
        var payload = JsonSerializer.Serialize(request);
        if (payload.Length > Maximum) throw new ArgumentException("Native process launch configuration exceeds 1000000 characters.");
        var assembly = typeof(CliProcessWorker).Assembly.Location;
        var apphost = Path.ChangeExtension(assembly, OperatingSystem.IsWindows() ? ".exe" : null);
        var start = new ProcessStartInfo(File.Exists(apphost) ? apphost : "dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = target.StandardOutputEncoding,
            StandardErrorEncoding = target.StandardErrorEncoding, CreateNoWindow = true
        };
        if (!File.Exists(apphost)) start.ArgumentList.Add(assembly);
        start.ArgumentList.Add(OperatingSystem.IsLinux() ? CliLinuxProcessWorker.Argument : Argument);
        if (OperatingSystem.IsLinux()) start.ArgumentList.Add(cleanupPipe ?? throw new ArgumentException("Linux native ownership requires a private cleanup pipe."));
        return (start, payload);
    }
    internal static async Task<int> RunAsync()
    {
        Console.InputEncoding = new UTF8Encoding(false); Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var buffer = new char[4096]; var text = new StringBuilder();
            while (true)
            {
                var count = await Console.In.ReadAsync(buffer.AsMemory(), deadline.Token).ConfigureAwait(false);
                if (count == 0) break;
                if (text.Length + count > Maximum) throw new ArgumentException("Launch configuration is too large.");
                text.Append(buffer, 0, count);
            }
            var request = JsonSerializer.Deserialize<Request>(text.ToString()) ?? throw new ArgumentException("Launch configuration is missing.");
            var start = new ProcessStartInfo(request.FileName) { Arguments = request.Arguments, WorkingDirectory = request.Directory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
            foreach (var arg in request.ArgumentList) start.ArgumentList.Add(arg);
            start.Environment.Clear(); foreach (var pair in request.Environment) start.Environment[pair.Key] = pair.Value;
            using var process = Process.Start(start) ?? throw new IOException("Native command did not start.");
            process.StandardInput.Close(); // CLI shell/browser tools have no interactive stdin contract.
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (Exception ex) { Console.Error.WriteLine("CLI native launch failed: " + ex.Message); return 127; }
    }
}
