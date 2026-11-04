using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Tools.Models;
using Automaton.Tools.Services;
using Automaton.Tools.Tools;

namespace Automaton.Cli.Services;

internal sealed class CliShellTool(CliProcessHost host, CliBackgroundProcesses background) : BaseTool<ShellToolParameters>, IRemoteInvokable
{
    public override string Id => "shell";
    public override string Description => "Execute a shell command in the selected working folder. Background jobs belong to this CLI process; use process_status/wait/cancel. Both streams retain at most 65536 characters, including output without newlines. Timeout defaults to 120000 ms, maximum 600000.";
    public override JsonSchema Parameters { get; } = new ShellTool(new BackgroundProcessManager()).Parameters;
    protected override async Task<ToolResult> ExecuteInternalAsync(ShellToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Command) || string.IsNullOrWhiteSpace(parameters.Description)) throw new ArgumentException("command and description are required.");
        var timeout = parameters.Timeout ?? 120000;
        if (timeout is < 1 or > 600000) throw new ArgumentException("Shell timeout must be 1–600000 milliseconds.");
        var directory = Path.GetFullPath(parameters.Workdir ?? context.Directory, Path.GetFullPath(context.Directory));
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("Shell working directory must exist.");
        context.CancellationToken.ThrowIfCancellationRequested();
        if (context.AskPermissionCallback == null) throw new UnauthorizedAccessException("Shell execution requires a foreground permission policy.");
        await context.AskPermissionCallback(new PermissionRequest { Permission = "shell", Patterns = [parameters.Command], Always = ["*"], Metadata = new() { ["command"] = parameters.Command, ["workdir"] = directory } });
        await context.AskPermissionCallback(new PermissionRequest { Permission = "external_directory", Patterns = [Path.Combine(directory, "*")], Metadata = new() { ["directory"] = directory } });
        context.CancellationToken.ThrowIfCancellationRequested();
        var start = StartInfo(parameters.Command, parameters.Shell, directory);
        if (parameters.Background == true)
        {
            var snapshot = background.Start(start, parameters.Description, parameters.Command, timeout, context.UIMessageCallback, context.CancellationToken);
            return CliProcessTool.Result(snapshot, "Background process started");
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, host.Token); stop.CancelAfter(timeout);
        CliOwnedProcess? process = null;
        try { process = host.Start(start, stop.Token); await process.Completion.WaitAsync(stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (process != null) await process.StopAsync().ConfigureAwait(false);
            if (context.CancellationToken.IsCancellationRequested) throw new OperationCanceledException(context.CancellationToken);
            if (host.Token.IsCancellationRequested) throw new OperationCanceledException(host.Token);
            throw new TimeoutException($"Shell timed out after {timeout} ms. Its process tree was stopped; inspect side effects before retrying.");
        }
        finally { if (process != null) await process.DisposeAsync().ConfigureAwait(false); }
        var stdout = process.Stdout; var stderr = process.Stderr;
        return new ToolResult { Title = parameters.Description,
            Output = $"Output:\n{stdout.Text}\nError output:\n{stderr.Text}\nExit code: {process.ExitCode}" + (stdout.Truncated || stderr.Truncated ? "\nOutput truncated: the last 65536 characters of each stream are retained." : ""),
            Metadata = new() { ["output"] = stdout.Text, ["error"] = stderr.Text, ["exitCode"] = process.ExitCode ?? -1, ["description"] = parameters.Description,
                ["command"] = parameters.Command, ["background"] = false, ["stdoutCharacters"] = stdout.Characters, ["stderrCharacters"] = stderr.Characters, ["outputTruncated"] = stdout.Truncated || stderr.Truncated } };
    }
    internal static ProcessStartInfo StartInfo(string command, string? shell, string directory)
    {
        shell ??= OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/bash";
        var start = new ProcessStartInfo(shell) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false) };
        var name = Path.GetFileNameWithoutExtension(shell).ToLowerInvariant();
        if (name == "cmd") start.Arguments = "/d /s /c \"" + command + "\"";
        else if (name is "powershell" or "pwsh") { foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command }) start.ArgumentList.Add(argument); }
        else { start.ArgumentList.Add("-c"); start.ArgumentList.Add(command); }
        return start;
    }
}

internal sealed class CliProcessTool(CliBackgroundProcesses background, string action) : ITool
{
    public string Id => "process_" + action;
    public string Description => $"{action} a background job owned by this CLI process. Cancellation reports completion only after process exit and capture cleanup.";
    public JsonSchema Parameters { get; } = action == "wait" ? new ProcessWaitTool(new BackgroundProcessManager()).Parameters : action == "cancel" ? new ProcessCancelTool(new BackgroundProcessManager()).Parameters : new ProcessStatusTool(new BackgroundProcessManager()).Parameters;
    public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
    {
        var values = JsonSerializer.Deserialize<ProcessWaitToolParameters>(args, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("Process arguments are required.");
        if (string.IsNullOrWhiteSpace(values.JobId)) throw new ArgumentException("jobId is required.");
        context.CancellationToken.ThrowIfCancellationRequested();
        var timeout = values.Timeout ?? 1000;
        if (timeout is < 1 or > 60000) throw new ArgumentException("Process wait timeout must be 1–60000 milliseconds.");
        var snapshot = action switch { "wait" => await background.WaitAsync(values.JobId, timeout, context.CancellationToken), "cancel" => await background.CancelAsync(values.JobId, context.CancellationToken), _ => background.Status(values.JobId) };
        return Result(snapshot, "Process " + action);
    }
    internal static ToolResult Result(CliBackgroundSnapshot snapshot, string title) => new()
    {
        Title = title, Output = $"Job ID: {snapshot.JobId}\nStatus: {snapshot.Status}\nDescription: {snapshot.Description}\nPID: {snapshot.ProcessId}\nExit code: {snapshot.ExitCode}\nRecent stdout:\n{snapshot.Stdout.Text}\nRecent stderr:\n{snapshot.Stderr.Text}" + (snapshot.Error == null ? "" : "\nCleanup error: " + snapshot.Error),
        Metadata = new() { ["jobId"] = snapshot.JobId, ["isRunning"] = snapshot.IsRunning, ["status"] = snapshot.Status, ["pid"] = snapshot.ProcessId, ["exitCode"] = snapshot.ExitCode ?? -1,
            ["stdoutLines"] = snapshot.Stdout.Lines, ["stderrLines"] = snapshot.Stderr.Lines, ["outputTruncated"] = snapshot.Stdout.Truncated || snapshot.Stderr.Truncated }
    };
}
