using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;
using Automaton.Tools.Services;

namespace Automaton.Tools.Tools;

using Debug = AutomatonDebug;

/// <summary>
/// Tool for executing PowerShell commands.
/// </summary>
public class PowerShellTool : BaseTool<PowerShellToolParameters>, IRemoteInvokable
{
    private readonly BackgroundProcessManager _backgroundProcessManager;

    public override string Id => "powershell";

    public override string Description => "Executes a given PowerShell command. For potentially blocking or long-running commands, set background=true and then use process_wait, process_status, or process_cancel so the app stays responsive while the command runs.";

    public override JsonSchema Parameters { get; }

    public PowerShellTool(BackgroundProcessManager backgroundProcessManager)
    {
        _backgroundProcessManager = backgroundProcessManager;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["command"] = Property("string", "The PowerShell command to execute"),
                ["timeout"] = Property("integer", "Optional timeout in milliseconds (max 600000). Defaults to 120000 (2 minutes)."),
                ["workdir"] = Property("string", "The working directory to run the command in. Defaults to current directory. Use this instead of 'cd' commands."),
                ["description"] = Property("string", "Clear, concise description of what this command does in 5-10 words. Examples: 'List files in current directory', 'Show working tree status', 'Install package dependencies'"),
                ["background"] = Property("boolean", "Set true for potentially blocking or long-running commands. The tool will return a jobId immediately so you can monitor it with process_wait or process_status."),
                ["deviceId"] = Property("string", "Optional. Run this command on a remote Automaton device instead of locally. Accepts the device ID (GUID) or the device name. Leave unset to run on this device.")
            },
            new List<string> { "command", "description" }
        );
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(PowerShellToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PowerShellTool.ExecuteInternalAsync] Entering for command: {parameters.Description}");
        
        if (string.IsNullOrEmpty(parameters.Command))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[PowerShellTool.ExecuteInternalAsync] command is required");
            throw new ArgumentException("command is required");
        }

        if (string.IsNullOrEmpty(parameters.Description))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[PowerShellTool.ExecuteInternalAsync] description is required");
            throw new ArgumentException("description is required");
        }

        var workdir = parameters.Workdir ?? context.Directory;
        if (!Path.IsPathRooted(workdir))
        {
            workdir = Path.Combine(context.Directory, workdir);
        }

        if (!Directory.Exists(workdir))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[PowerShellTool.ExecuteInternalAsync] Working directory not found: {workdir}");
            throw new DirectoryNotFoundException($"Working directory not found: {workdir}");
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[PowerShellTool.ExecuteInternalAsync] Working directory: {workdir}");

        var processStartInfo = new ProcessStartInfo
        {
            FileName = GetPowerShellPath(),
            Arguments = GetPowerShellArguments(parameters.Command),
            WorkingDirectory = workdir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (parameters.Background == true)
        {
            var snapshot = _backgroundProcessManager.Start(
                Id,
                parameters.Description,
                parameters.Command,
                processStartInfo,
                context.UIMessageCallback);

            return new ToolResult
            {
                Title = parameters.Description,
                Output = $"Started background job {snapshot.JobId} for PowerShell command: {parameters.Command}\nUse process_wait or process_status with this jobId to monitor progress.",
                Metadata = new Dictionary<string, object>
                {
                    ["jobId"] = snapshot.JobId,
                    ["command"] = parameters.Command,
                    ["background"] = true,
                    ["pid"] = snapshot.ProcessId ?? -1
                }
            };
        }

        var output = new StringBuilder();
        var errorOutput = new StringBuilder();
        int exitCode = 0;

        try
        {
            using var process = new Process();
            process.StartInfo = processStartInfo;

            // Update metadata with empty output initially
            context.MetadataCallback?.Invoke("powershell", new Dictionary<string, object>
            {
                ["output"] = "",
                ["description"] = parameters.Description
            });

            process.Start();

            var timeout = parameters.Timeout ?? 120000; // 2 minutes default
            var cts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            cts.CancelAfter(timeout);

            // Read output asynchronously
            var readOutput = process.StandardOutput.ReadToEndAsync();
            var readError = process.StandardError.ReadToEndAsync();

            await Task.WhenAll(
                WaitForExitAsync(process, cts.Token),
                readOutput,
                readError
            );

            if (!process.HasExited)
            {
                process.Kill(true);
                throw new TimeoutException($"Command timed out after {timeout}ms");
            }

            exitCode = process.ExitCode;
            output.Append(await readOutput);
            errorOutput.Append(await readError);

            // Update metadata with final output
            context.MetadataCallback?.Invoke("powershell", new Dictionary<string, object>
            {
                ["output"] = output.ToString(),
                ["description"] = parameters.Description,
                ["exitCode"] = exitCode
            });
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw new TaskCanceledException("Command execution was cancelled by user");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to execute command: {ex.Message}", ex);
        }

        var fullOutput = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(output.ToString()))
        {
            fullOutput.AppendLine("Output:");
            fullOutput.AppendLine(output.ToString());
        }

        if (!string.IsNullOrWhiteSpace(errorOutput.ToString()))
        {
            fullOutput.AppendLine();
            fullOutput.AppendLine("Error output:");
            fullOutput.AppendLine(errorOutput.ToString());
        }

        fullOutput.AppendLine();
        fullOutput.AppendLine($"Exit code: {exitCode}");

        return new ToolResult
        {
            Title = parameters.Description,
            Output = fullOutput.ToString(),
            Metadata = new Dictionary<string, object>
            {
                ["output"] = output.ToString(),
                ["error"] = errorOutput.ToString(),
                ["exitCode"] = exitCode,
                ["description"] = parameters.Description,
                ["command"] = parameters.Command,
                ["background"] = false
            }
        };
    }

    private async Task WaitForExitAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(true);
            }
            throw;
        }
    }

    private string GetPowerShellPath()
    {
        // Try to find PowerShell path based on Windows version
        if (OperatingSystem.IsWindows())
        {
            // Check for PowerShell 7+ first (pwsh.exe)
            var pwshPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "PowerShell", "7", "pwsh.exe");
            if (File.Exists(pwshPath))
            {
                return pwshPath;
            }

            pwshPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
            if (File.Exists(pwshPath))
            {
                return pwshPath;
            }

            // Fall back to Windows PowerShell (powershell.exe)
            return "powershell.exe";
        }
        else
        {
            return "/usr/bin/pwsh";
        }
    }

    private string GetPowerShellArguments(string command)
    {
        // Use -Command for single command execution
        // Escape double quotes and wrap in single quotes
        var escapedCommand = command.Replace("'", "''");
        return $"-NoProfile -NonInteractive -Command '{escapedCommand}'";
    }
}
