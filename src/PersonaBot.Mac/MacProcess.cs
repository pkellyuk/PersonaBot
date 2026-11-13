using System.Diagnostics;

namespace PersonaBot.Mac;

internal static class MacProcess
{
    public static async Task<string> RunAsync(string executable, IEnumerable<string> arguments, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        MacLog.Write($"MacProcess.RunAsync enter: {Path.GetFileName(executable)}");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        using var process = Process.Start(info) ?? throw new IOException("Could not start " + executable);
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token);
            var text = await output;
            var error = await errors;
            MacLog.Write($"MacProcess.RunAsync exit: {Path.GetFileName(executable)}, code {process.ExitCode}");
            if (process.ExitCode != 0)
            {
                throw new IOException($"{Path.GetFileName(executable)} exited with {process.ExitCode}: {error}");
            }
            return text;
        }
        catch
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            throw;
        }
    }
}
