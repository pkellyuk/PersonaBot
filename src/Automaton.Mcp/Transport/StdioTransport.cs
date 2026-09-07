using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Services;

namespace Automaton.Mcp.Transport;

/// <summary>
/// MCP stdio transport: launches the server as a child process and exchanges
/// newline-delimited JSON-RPC messages over stdin/stdout. stderr is logged.
/// </summary>
public sealed class StdioTransport : IMcpTransport
{
    private readonly string _command;
    private readonly IReadOnlyList<string> _arguments;
    private readonly string? _workingDirectory;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private readonly string _logName;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private Process? _process;
    private bool _closedRaised;
    private bool _disposed;

    public event Action<JsonObject>? MessageReceived;
    public event Action<string>? Closed;

    public StdioTransport(
        string command,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        string logName)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new ArgumentException("Command must not be empty.", nameof(command));
        }

        _command = command;
        _arguments = arguments ?? Array.Empty<string>();
        _environment = environment ?? new Dictionary<string, string>();
        _workingDirectory = workingDirectory;
        _logName = string.IsNullOrWhiteSpace(logName) ? command : logName;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[MCP][StdioTransport.StartAsync] Entering for '{_logName}': {_command} {string.Join(' ', _arguments)}");

        var (fileName, prefixArguments) = ResolveExecutable(_command);

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };

        foreach (var prefixArgument in prefixArguments)
        {
            startInfo.ArgumentList.Add(prefixArgument);
        }

        foreach (var argument in _arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (!string.IsNullOrWhiteSpace(_workingDirectory))
        {
            startInfo.WorkingDirectory = _workingDirectory;
        }

        foreach (var pair in _environment)
        {
            startInfo.Environment[pair.Key] = pair.Value;
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Exited += (_, _) => RaiseClosed($"Process '{_logName}' exited with code {SafeExitCode(process)}");

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start MCP server process '{_command}'.");
            }

            // An MCP server is ours for as long as we live and useless after; a hard kill of
            // the app should not leave one behind holding whatever it opened.
            ChildProcessJob.Shared.TryAssign(process);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[MCP][StdioTransport.StartAsync] Failed to start '{_logName}': {ex.Message}");
            process.Dispose();
            throw new InvalidOperationException($"Failed to start MCP server '{_logName}' ({_command}): {ex.Message}", ex);
        }

        // stdin must be UTF-8 without BOM; wrap the raw stream so Windows doesn't use the console codepage.
        _process = process;
        _ = Task.Run(() => ReadStdoutLoopAsync(process), CancellationToken.None);
        _ = Task.Run(() => ReadStderrLoopAsync(process), CancellationToken.None);

        AutomatonDebug.Log($"[MCP][StdioTransport.StartAsync] Started '{_logName}' pid={process.Id}");
        return Task.CompletedTask;
    }

    public async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
    {
        if (message == null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        var process = _process;
        if (process == null || process.HasExited)
        {
            throw new InvalidOperationException($"MCP server '{_logName}' is not running.");
        }

        var json = message.ToJsonString(new JsonSerializerOptions { WriteIndented = false });

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await process.StandardInput.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Resolves the configured command to something CreateProcess can launch. On Windows,
    /// commands like "npx"/"uvx" are .cmd/.bat shims that Process.Start (UseShellExecute=false)
    /// cannot start directly, so they are wrapped in "cmd.exe /c". Everything else is passed
    /// through untouched.
    /// </summary>
    private static (string FileName, IReadOnlyList<string> PrefixArguments) ResolveExecutable(string command)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (command, Array.Empty<string>());
        }

        var extension = Path.GetExtension(command);
        if (string.Equals(extension, ".cmd", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".bat", StringComparison.OrdinalIgnoreCase))
        {
            return ("cmd.exe", new[] { "/c", command });
        }

        // Bare name (no extension, no path separator): check whether PATH resolves it to a
        // .cmd/.bat shim (npm/npx/uvx and friends) that needs the cmd host.
        if (extension.Length == 0 && !command.Contains('\\') && !command.Contains('/'))
        {
            var pathDirectories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

            foreach (var directory in pathDirectories)
            {
                if (File.Exists(Path.Combine(directory, command + ".exe")))
                {
                    return (command, Array.Empty<string>());
                }

                if (File.Exists(Path.Combine(directory, command + ".cmd")) ||
                    File.Exists(Path.Combine(directory, command + ".bat")))
                {
                    AutomatonDebug.Log($"[MCP][StdioTransport.ResolveExecutable] '{command}' is a cmd shim; launching via cmd.exe /c");
                    return ("cmd.exe", new[] { "/c", command });
                }
            }
        }

        return (command, Array.Empty<string>());
    }

    private async Task ReadStdoutLoopAsync(Process process)
    {
        AutomatonDebug.Log($"[MCP][StdioTransport.ReadStdoutLoop] Started for '{_logName}'");
        try
        {
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line == null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonObject? parsed = null;
                try
                {
                    parsed = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException ex)
                {
                    AutomatonDebug.LogWarning($"[MCP][StdioTransport.ReadStdoutLoop] '{_logName}' emitted non-JSON line ({ex.Message}): {Truncate(line, 300)}");
                }

                if (parsed != null)
                {
                    MessageReceived?.Invoke(parsed);
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[MCP][StdioTransport.ReadStdoutLoop] '{_logName}' read loop ended: {ex.Message}");
        }

        RaiseClosed($"stdout closed for '{_logName}'");
        AutomatonDebug.Log($"[MCP][StdioTransport.ReadStdoutLoop] Exiting for '{_logName}'");
    }

    private async Task ReadStderrLoopAsync(Process process)
    {
        try
        {
            while (true)
            {
                var line = await process.StandardError.ReadLineAsync().ConfigureAwait(false);
                if (line == null)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(line))
                {
                    AutomatonDebug.Log($"[MCP][{_logName}][stderr] {Truncate(line, 500)}");
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"[MCP][StdioTransport.ReadStderrLoop] '{_logName}' stderr loop ended: {ex.Message}");
        }
    }

    private void RaiseClosed(string reason)
    {
        if (_closedRaised)
        {
            return;
        }

        _closedRaised = true;
        AutomatonDebug.Log($"[MCP][StdioTransport] Closed: {reason}");
        Closed?.Invoke(reason);
    }

    private static string SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode.ToString();
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength] + "…";
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AutomatonDebug.Log($"[MCP][StdioTransport.DisposeAsync] Entering for '{_logName}'");

        var process = _process;
        _process = null;
        if (process != null)
        {
            try
            {
                if (!process.HasExited)
                {
                    // Close stdin first so well-behaved servers exit on their own.
                    try
                    {
                        process.StandardInput.Close();
                    }
                    catch (Exception)
                    {
                        // Stream may already be broken; killing below is the fallback.
                    }

                    if (!process.WaitForExit(2000))
                    {
                        AutomatonDebug.Log($"[MCP][StdioTransport.DisposeAsync] Killing '{_logName}' (did not exit after stdin close)");
                        process.Kill(entireProcessTree: true);
                    }
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"[MCP][StdioTransport.DisposeAsync] Error stopping '{_logName}': {ex.Message}");
            }
            finally
            {
                process.Dispose();
            }
        }

        _writeLock.Dispose();
        AutomatonDebug.Log($"[MCP][StdioTransport.DisposeAsync] Exiting for '{_logName}'");
        await Task.CompletedTask;
    }
}
