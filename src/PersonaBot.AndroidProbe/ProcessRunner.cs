using System.Diagnostics;

namespace PersonaBot.AndroidProbe;

public sealed record ProcessOutcome(int ExitCode, TimeSpan Elapsed, bool TimedOut);

/// <summary>Runs one native process from the app's own process, streaming its output to <see cref="ProbeLog"/>.</summary>
public static class ProcessRunner
{
    public static async Task<ProcessOutcome> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string workingDirectory,
        TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new ArgumentException("An executable is required.", nameof(executable));
        }
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(environment);
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            throw new ArgumentException("A working directory is required.", nameof(workingDirectory));
        }
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "The timeout must be positive.");
        }

        ProbeLog.Info($"ProcessRunner.RunAsync enter: {executable} {string.Join(' ', arguments)} (cwd={workingDirectory}, timeout={timeout.TotalSeconds:0}s)");
        foreach (var pair in environment)
        {
            ProbeLog.Info($"  env {pair.Key}={pair.Value}");
        }

        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = workingDirectory
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        foreach (var pair in environment)
        {
            info.Environment[pair.Key] = pair.Value;
        }

        var watch = Stopwatch.StartNew();
        Process process;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception ex)
        {
            ProbeLog.Error($"ProcessRunner.RunAsync exit: could not start {executable}: {ex.GetType().Name}: {ex.Message}");
            return new ProcessOutcome(-1, watch.Elapsed, false);
        }

        using (process)
        {
            process.StandardInput.Close();
            var stdout = PumpAsync(process.StandardOutput, "out");
            var stderr = PumpAsync(process.StandardError, "err");
            using var cancel = new CancellationTokenSource(timeout);
            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(cancel.Token);
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
                ProbeLog.Error($"ProcessRunner: timed out after {timeout.TotalSeconds:0}s; killing {executable}");
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    ProbeLog.Error("ProcessRunner: kill failed: " + ex.Message);
                }
                await process.WaitForExitAsync();
            }
            await Task.WhenAll(stdout, stderr);
            var outcome = new ProcessOutcome(timedOut ? -2 : process.ExitCode, watch.Elapsed, timedOut);
            ProbeLog.Info($"ProcessRunner.RunAsync exit: code={outcome.ExitCode} elapsed={outcome.Elapsed.TotalSeconds:0.0}s timedOut={outcome.TimedOut}");
            return outcome;
        }
    }

    private static async Task PumpAsync(StreamReader reader, string label)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            ProbeLog.Info($"[{label}] {line}");
        }
    }
}
