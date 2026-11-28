using System.Diagnostics;
using System.Text;

namespace PersonaBot.Android.Proot;

/// <summary>
/// One long-lived shell inside the guest for frequent small commands (xdotool, screenshots), so
/// each pointer move does not pay for starting proot. Commands run one at a time; each ends with
/// a unique marker carrying its exit status.
/// </summary>
public sealed class ProotControl : IDisposable
{
    private readonly ProotHost _host;
    private readonly string _name;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;

    public ProotControl(ProotHost host, string name)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _name = string.IsNullOrWhiteSpace(name) ? "control" : name;
    }

    private Process Ensure()
    {
        if (_process is { HasExited: false })
        {
            return _process;
        }
        PersonaBotLog.Info($"ProotControl[{_name}]: starting its guest shell");
        _process?.Dispose();
        _process = Process.Start(_host.StartInfo("/bin/sh")) ?? throw new IOException(Loc.Text("proot could not start the control shell."));
        _process.StandardInput.AutoFlush = true;
        _process.StandardInput.NewLine = "\n";
        // Errors go to the shell's stdout, so they reach the caller with the command's output.
        _process.StandardInput.WriteLine("exec 2>&1");
        return _process;
    }

    /// <summary>Runs one command and returns its exit status and output.</summary>
    public async Task<(int ExitCode, string Output)> RunAsync(string command, TimeSpan timeout, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        await _gate.WaitAsync(token);
        try
        {
            var process = Ensure();
            var marker = "PERSONABOT_DONE_" + Guid.NewGuid().ToString("N");
            await process.StandardInput.WriteLineAsync(command + "\nprintf '\\n" + marker + ":%s\\n' \"$?\"");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(timeout);
            var output = new StringBuilder();
            try
            {
                while (true)
                {
                    var line = await process.StandardOutput.ReadLineAsync(limit.Token) ?? throw new IOException(Loc.Format("The {0} guest shell exited.", _name));
                    if (line.StartsWith(marker + ":", StringComparison.Ordinal))
                    {
                        var code = int.TryParse(line.AsSpan(marker.Length + 1), out var parsed) ? parsed : -1;
                        return (code, output.ToString().TrimEnd('\n'));
                    }
                    if (output.Length < 64000)
                    {
                        output.AppendLine(line);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The shell is now out of step with its markers; replace it.
                PersonaBotLog.Warn($"ProotControl[{_name}]: '{command}' did not finish in {timeout.TotalSeconds:0}s; restarting the shell");
                Kill();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Runs a command and throws when it fails, for input that must not fail silently.</summary>
    public void Run(string command, TimeSpan? timeout = null)
    {
        var (code, output) = RunAsync(command, timeout ?? TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        if (code != 0)
        {
            throw new IOException($"Guest command failed ({code}): {command}: {output}");
        }
    }

    private void Kill()
    {
        try
        {
            _process?.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            PersonaBotLog.Warn($"ProotControl[{_name}]: kill failed: {ex.Message}");
        }
        _process?.Dispose();
        _process = null;
    }

    public void Dispose()
    {
        Kill();
        _gate.Dispose();
    }
}
