using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Cli.Services;

internal sealed class CliCSharpScriptTool(CliProcessHost host, IToolRegistry registry) : BaseTool<CSharpScriptToolParameters>
{
    public override string Id => "csharp_script";
    public override string Description => "Executes unrestricted C#/.NET in a CLI-owned worker process in the selected folder. Stop/timeout terminates the worker and descendants. Console output is bounded to 65536 characters per stream. Globals: WorkingDirectory, CancellationToken, Context snapshot, Services/GetService<IToolRegistry>() bridging the available host tools. Other live app services are unavailable. Runtime failures are never replayed. noTimeout disables only this tool's deadline; turn and host cancellation still apply.";
    public override JsonSchema Parameters { get; } = new()
    {
        Type = "object", Required = ["script"], Properties = new()
        {
            ["script"] = new() { Type = "string", Description = "C# script, at most 1000000 characters. Runs in an owned worker with full .NET access, not an OS sandbox." },
            ["timeoutMs"] = new() { Type = "integer", Description = "Execution/startup/bridge deadline, 1–1800000 ms; default 120000." },
            ["workdir"] = new() { Type = "string", Description = "Existing working folder, relative to the selected chat folder when not absolute." },
            ["noTimeout"] = new() { Type = "boolean", Description = "Disable this tool's deadline; turn/host cancellation still stops its process." }
        }
    };
    protected override async Task<ToolResult> ExecuteInternalAsync(CSharpScriptToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Script) || parameters.Script.Length > 1_000_000) throw new ArgumentException("script must contain 1–1000000 characters.");
        if (parameters.TimeoutMs is < 1 or > 1800000) throw new ArgumentException("timeoutMs must be 1–1800000.");
        var directory = Path.GetFullPath(string.IsNullOrWhiteSpace(parameters.Workdir) ? context.Directory : parameters.Workdir, Path.GetFullPath(context.Directory));
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("Script working directory must exist.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, host.Token);
        var timeout = parameters.NoTimeout ? (int?)null : parameters.TimeoutMs ?? 120000;
        var elapsed = new Stopwatch();
        var preview = parameters.Script[..Math.Min(parameters.Script.Length, 240)];
        var permission = new PermissionRequest { Permission = Id, Patterns = [preview], Always = ["*"], Metadata = new() { ["workdir"] = directory, ["scriptLength"] = parameters.Script.Length, ["scriptPreview"] = preview } };
        CliOwnedProcess? process = null; Task<ToolResult>? receiving = null; Task? connecting = null;
        var pipeName = "automaton-script-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            if (context.AskPermissionWithCancellationCallback != null) await context.AskPermissionWithCancellationCallback(permission, stop.Token).ConfigureAwait(false);
            else if (context.AskPermissionCallback != null) await context.AskPermissionCallback(permission).WaitAsync(stop.Token).ConfigureAwait(false);
            else throw new UnauthorizedAccessException("C# execution requires a foreground permission policy.");
            stop.Token.ThrowIfCancellationRequested();
            if (timeout.HasValue) stop.CancelAfter(timeout.Value);
            elapsed.Start();
            var tools = new List<ToolDefinition>();
            var ids = (context.AvailableToolIds ?? await registry.GetToolIdsAsync().ConfigureAwait(false)).Where(id => id != Id).Distinct(StringComparer.Ordinal).ToArray();
            if (ids.Length > 256) throw new InvalidOperationException("Script bridge catalog exceeds 256 tools.");
            foreach (var id in ids)
            {
                var tool = await registry.GetToolAsync(id).ConfigureAwait(false);
                if (tool != null) tools.Add(new() { Id = id, Description = tool.Description, Parameters = tool.Parameters });
            }
            if (tools.Count > 256) throw new InvalidOperationException("Script bridge catalog exceeds 256 tools.");
            var snapshot = CliScriptProtocol.Json(context).Deserialize<ToolContext>()!;
            snapshot.Directory = directory; snapshot.Worktree = directory;
            var request = new CliScriptWorker.Start(new() { Script = parameters.Script, Workdir = directory, NoTimeout = parameters.NoTimeout, TimeoutMs = parameters.TimeoutMs }, snapshot, tools,
                timeout.HasValue ? Math.Max(1, timeout.Value - checked((int)elapsed.ElapsedMilliseconds)) : null, AutomatonPaths.HomeDirectory);
            connecting = pipe.WaitForConnectionAsync(stop.Token);
            process = host.Start(StartInfo(pipeName, directory), stop.Token);
            await Task.WhenAny(connecting, process.Completion).WaitAsync(stop.Token).ConfigureAwait(false);
            if (!connecting.IsCompleted) { await process.Completion.ConfigureAwait(false); throw new IOException("Script worker exited before connecting: " + process.Stderr.Text); }
            await connecting.ConfigureAwait(false);
            await CliScriptProtocol.WriteAsync(pipe, new("start", CliScriptProtocol.Json(request)), stop.Token).ConfigureAwait(false);
            receiving = ServeAsync(pipe, context, tools, directory, stop.Token);
            var result = await receiving.WaitAsync(stop.Token).ConfigureAwait(false);
            await process.Completion.WaitAsync(stop.Token).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException("Script worker failed after its result: " + process.Stderr.Text);
            return result;
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            context.CancellationToken.ThrowIfCancellationRequested(); host.Token.ThrowIfCancellationRequested();
            throw new TimeoutException($"C# script exceeded {timeout} ms; its owned worker was stopped. Inspect side effects before retrying.");
        }
        finally
        {
            stop.Cancel();
            try { if (process != null) await process.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                if (receiving != null) try { await receiving.ConfigureAwait(false); } catch (Exception) { }
                if (connecting != null) try { await connecting.ConfigureAwait(false); } catch (Exception) { }
            }
        }
    }
    private static ProcessStartInfo StartInfo(string pipeName, string directory)
    {
        var assembly = typeof(CliCSharpScriptTool).Assembly.Location;
        var apphost = OperatingSystem.IsWindows() ? Path.ChangeExtension(assembly, ".exe") : Path.Combine(Path.GetDirectoryName(assembly)!, Path.GetFileNameWithoutExtension(assembly));
        var start = new ProcessStartInfo(File.Exists(apphost) ? apphost : "dotnet") { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (!File.Exists(apphost)) start.ArgumentList.Add(assembly);
        start.ArgumentList.Add(CliScriptWorker.Argument); start.ArgumentList.Add(pipeName); return start;
    }
    private async Task<ToolResult> ServeAsync(Stream pipe, ToolContext context, List<ToolDefinition> tools, string directory, CancellationToken token)
    {
        var calls = 0; var events = 0; var allowed = tools.Select(tool => tool.Id).ToHashSet(StringComparer.Ordinal);
        var nested = CliScriptProtocol.Json(context).Deserialize<ToolContext>()!;
        nested.Directory = directory; nested.Worktree = directory; nested.CancellationToken = token; nested.AvailableToolIds = allowed;
        nested.AskPermissionWithCancellationCallback = context.AskPermissionWithCancellationCallback;
        nested.AskQuestionWithCancellationCallback = context.AskQuestionWithCancellationCallback;
        nested.AskPermissionCallback = request => context.AskPermissionWithCancellationCallback?.Invoke(request, token) ?? throw new NotSupportedException("This host cannot cancel a nested permission prompt.");
        nested.AskQuestionCallback = request => context.AskQuestionWithCancellationCallback?.Invoke(request, token) ?? throw new NotSupportedException("This host cannot cancel a nested question.");
        nested.UIMessageCallback = context.UIMessageCallback; nested.ProgressCallback = context.ProgressCallback; nested.MetadataCallback = context.MetadataCallback;
        while (true)
        {
            var frame = await CliScriptProtocol.ReadAsync(pipe, token).ConfigureAwait(false);
            if (frame.Kind == "result") return frame.Data.Deserialize<ToolResult>() ?? throw new IOException("Missing script result.");
            if (++events > 256) throw new IOException("Script bridge exceeded 256 requests.");
            object? data = null; string? error = null;
            try
            {
                token.ThrowIfCancellationRequested();
                switch (frame.Kind)
                {
                    case "tool":
                        var invocation = frame.Data.Deserialize<CliScriptWorker.Invocation>() ?? throw new IOException("Missing tool invocation.");
                        if (!allowed.Contains(invocation.Id)) throw new UnauthorizedAccessException("Tool is outside this script's available host catalog.");
                        if (++calls > 16) throw new InvalidOperationException("Script bridge exhausted its 16 host-tool calls.");
                        var tool = await registry.GetToolAsync(invocation.Id).ConfigureAwait(false) ?? throw new InvalidOperationException("Host tool is no longer available.");
                        data = await CliBudgetedTool.Wrap(tool).ExecuteAsync(invocation.Arguments, nested).ConfigureAwait(false); break;
                    case "permission": await nested.AskPermissionCallback(frame.Data.Deserialize<PermissionRequest>()!).ConfigureAwait(false); break;
                    case "question": data = await nested.AskQuestionCallback(frame.Data.Deserialize<QuestionRequest>()!).ConfigureAwait(false); break;
                    case "ui": nested.UIMessageCallback?.Invoke(frame.Data.Deserialize<UIMessage>()!); break;
                    case "progress": nested.ProgressCallback?.Invoke(frame.Data.GetString() ?? ""); break;
                    case "metadata": nested.MetadataCallback?.Invoke(frame.Data.GetProperty("name").GetString()!, frame.Data.GetProperty("metadata").Deserialize<Dictionary<string, object>>()!); break;
                    default: throw new IOException("Unsupported script bridge request.");
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { error = ex.Message; }
            await CliScriptProtocol.WriteAsync(pipe, new("reply", CliScriptProtocol.Json(data), error == null, error), token).ConfigureAwait(false);
        }
    }
}
