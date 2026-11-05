using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class ScriptWorkerTests
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "scripts", Guid.NewGuid().ToString("N"))).FullName;
    private ToolContext Context(CancellationToken token = default) => new()
    {
        Directory = _folder, Worktree = _folder, SessionId = "script-session", ConversationStateId = "script-chat",
        CancellationToken = token, AskPermissionCallback = _ => Task.CompletedTask,
        AskPermissionWithCancellationCallback = (_, token) => { token.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    };
    private static string Args(string script, int timeout = 15000, bool noTimeout = false) => JsonSerializer.Serialize(new { script, timeoutMs = timeout, noTimeout });
    private static JsonElement Payload(ToolResult result) { using var document = JsonDocument.Parse(result.Output); return document.RootElement.Clone(); }
    private async Task Started(string path)
    {
        var until = DateTime.UtcNow.AddSeconds(12);
        while (!File.Exists(path) && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.True(File.Exists(path), "Script never reached its controlled execution marker.");
    }
    private static void Exited(int pid)
    {
        try { using var process = Process.GetProcessById(pid); Assert.True(process.HasExited, $"Owned script process {pid} survived cleanup."); }
        catch (ArgumentException) { }
    }
    [Fact]
    public async Task Worker_executes_full_DotNet_with_context_and_Unicode_without_mutating_the_host()
    {
        await using var host = new CliProcessHost(); var tool = new CliCSharpScriptTool(host, new ToolRegistry()); var before = Environment.CurrentDirectory;
        var result = await tool.ExecuteAsync(Args("Console.WriteLine(\"α+😀 stdout\"); Console.Error.WriteLine(\"α+😀 stderr\"); File.WriteAllText(\"written.txt\", WorkingDirectory); return new { pid = Environment.ProcessId, directory = Environment.CurrentDirectory, session = Context.SessionId };"), Context());
        var payload = Payload(result); Assert.True(payload.GetProperty("success").GetBoolean(), result.Output);
        Assert.Contains("α+😀 stdout", payload.GetProperty("stdout").GetString()); Assert.Contains("α+😀 stderr", payload.GetProperty("stderr").GetString());
        using var value = JsonDocument.Parse(payload.GetProperty("returnValue").GetString()!);
        var pid = value.RootElement.GetProperty("pid").GetInt32(); Assert.NotEqual(Environment.ProcessId, pid); Exited(pid);
        Assert.Equal(_folder, value.RootElement.GetProperty("directory").GetString()); Assert.Equal("script-session", value.RootElement.GetProperty("session").GetString());
        Assert.Equal(_folder, await File.ReadAllTextAsync(Path.Combine(_folder, "written.txt"))); Assert.Equal(before, Environment.CurrentDirectory);
        Assert.Equal("cli-worker", result.Metadata["executionHost"].ToString());
    }
    [Fact]
    public async Task Runtime_failure_is_reported_without_replaying_side_effects_and_compilation_errors_remain_explicit()
    {
        await using var host = new CliProcessHost(); var tool = new CliCSharpScriptTool(host, new ToolRegistry());
        var result = await tool.ExecuteAsync(Args("File.AppendAllText(\"once.txt\", \"once\"); throw new InvalidOperationException(\"expected script failure\");"), Context());
        Assert.False(Payload(result).GetProperty("success").GetBoolean()); Assert.Contains("expected script failure", Payload(result).GetProperty("error").GetString());
        Assert.Equal("once", await File.ReadAllTextAsync(Path.Combine(_folder, "once.txt")));
        var invalid = await tool.ExecuteAsync(Args("this is not valid C#;"), Context()); Assert.False(Payload(invalid).GetProperty("success").GetBoolean());
        Assert.Equal("CompilationError", Payload(invalid).GetProperty("errorType").GetString());
    }
    [Fact]
    public async Task Non_cooperative_script_cancellation_reaps_its_worker_and_descendants_even_with_noTimeout()
    {
        if (!OperatingSystem.IsWindows()) return; // Unix detached descendant release acceptance remains open.
        await using var host = new CliProcessHost(); var tool = new CliCSharpScriptTool(host, new ToolRegistry()); using var stop = new CancellationTokenSource();
        var pidFile = Path.Combine(_folder, "worker.pid");
        var source = $"File.WriteAllText({JsonSerializer.Serialize(pidFile)}, Environment.ProcessId.ToString()); var p = new System.Diagnostics.ProcessStartInfo(\"dotnet\") {{ UseShellExecute = false, CreateNoWindow = true }}; p.ArgumentList.Add({JsonSerializer.Serialize(McpFixtures.AssemblyPath)}); p.ArgumentList.Add(\"process\"); p.ArgumentList.Add(\"hang\"); p.ArgumentList.Add({JsonSerializer.Serialize(Path.Combine(_folder, "fixture.log"))}); using var child = System.Diagnostics.Process.Start(p); while(true) {{ }}";
        var running = tool.ExecuteAsync(Args(source, noTimeout: true), Context(stop.Token));
        await Started(pidFile); await Started(Path.Combine(_folder, "fixture.log")); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(8)));
        Exited(int.Parse(await File.ReadAllTextAsync(pidFile))); McpFixtures.AssertExited(_folder);
    }
    [Fact]
    public async Task Non_cooperative_timeout_stops_actual_executing_code_before_reporting_timeout()
    {
        await using var host = new CliProcessHost(); var tool = new CliCSharpScriptTool(host, new ToolRegistry());
        var marker = Path.Combine(_folder, "worker.pid");
        var running = tool.ExecuteAsync(Args($"File.WriteAllText({JsonSerializer.Serialize(marker)}, Environment.ProcessId.ToString()); Thread.Sleep(Timeout.Infinite);", timeout: 5000), Context());
        await Started(marker); await Assert.ThrowsAsync<TimeoutException>(() => running.WaitAsync(TimeSpan.FromSeconds(9)));
        Exited(int.Parse(await File.ReadAllTextAsync(marker)));
    }
    [Fact]
    public async Task Console_capture_and_return_values_are_bounded_and_return_failure_does_not_replay()
    {
        await using var host = new CliProcessHost(); var tool = new CliCSharpScriptTool(host, new ToolRegistry());
        var output = await tool.ExecuteAsync(Args("Console.Write(new string('x', 200000) + \"END\"); Console.Error.Write(new string('y', 200000) + \"END\"); return 42;"), Context());
        var payload = Payload(output); Assert.True(payload.GetProperty("success").GetBoolean());
        Assert.Equal(65536, payload.GetProperty("stdout").GetString()!.Length); Assert.EndsWith("END", payload.GetProperty("stderr").GetString());
        Assert.True(JsonSerializer.SerializeToElement(output.Metadata["stdoutTruncated"]).GetBoolean()); Assert.Equal(200003, JsonSerializer.SerializeToElement(output.Metadata["stdoutCharacters"]).GetInt64());
        var big = await tool.ExecuteAsync(Args("File.AppendAllText(\"return-once.txt\", \"once\"); return new { text = new string('z', 1000000) };"), Context());
        Assert.False(Payload(big).GetProperty("success").GetBoolean()); Assert.Contains("output limit", Payload(big).GetProperty("error").GetString());
        Assert.Equal("once", await File.ReadAllTextAsync(Path.Combine(_folder, "return-once.txt")));
    }
    [Fact]
    public async Task Host_tool_bridge_preserves_authoritative_scope_and_only_exposes_available_tools()
    {
        await using var host = new CliProcessHost(); var registry = new ToolRegistry(); var count = 0;
        await registry.RegisterAsync(new TestTool("allowed", context => { count++; Assert.Equal(_folder, context.Directory); Assert.Equal("script-session", context.SessionId); Assert.True(context.CancellationToken.CanBeCanceled); return Task.FromResult(new ToolResult { Output = "Host result" }); }));
        await registry.RegisterAsync(new TestTool("hidden", _ => throw new Exception("Hidden tool executed")));
        var context = Context(); context.AvailableToolIds = ["allowed", "csharp_script"];
        var tool = new CliCSharpScriptTool(host, registry);
        var result = await tool.ExecuteAsync(Args("var registry = GetService<IToolRegistry>()!; var ids = await registry.GetToolIdsAsync(); var tool = await registry.GetToolAsync(\"allowed\"); var result = await tool!.ExecuteAsync(\"{}\", new ToolContext { Directory = \"spoofed\" }); return new { ids, result.Output };"), context);
        var payload = Payload(result); Assert.True(payload.GetProperty("success").GetBoolean(), result.Output); Assert.Equal(1, count);
        using var value = JsonDocument.Parse(payload.GetProperty("returnValue").GetString()!); Assert.Equal("allowed", Assert.Single(value.RootElement.GetProperty("ids").EnumerateArray()).GetString()); Assert.Equal("Host result", value.RootElement.GetProperty("Output").GetString());
        Assert.Equal(_folder, context.Directory);
    }
    [Fact]
    public async Task Bridge_callbacks_use_the_script_lifetime_and_cancel_pending_questions_on_timeout()
    {
        await using var host = new CliProcessHost(); var tool = new CliCSharpScriptTool(host, new ToolRegistry()); var context = Context();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var left = false; var progress = new List<string>();
        context.ProgressCallback = message => progress.Add(message);
        context.AskQuestionWithCancellationCallback = async (_, token) => { entered.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); return QuestionResponse.Unanswered(); } finally { left = true; } };
        var running = tool.ExecuteAsync(Args("Context.ProgressCallback!(\"working\"); await Context.AskQuestionCallback!(new QuestionRequest()); return 1;", timeout: 5000), context);
        var first = await Task.WhenAny(entered.Task, running).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(first == entered.Task, running.IsCompletedSuccessfully ? (await running).Output : "Worker ended before question");
        await Assert.ThrowsAsync<TimeoutException>(() => running.WaitAsync(TimeSpan.FromSeconds(9)));
        Assert.True(left); Assert.Equal("working", Assert.Single(progress));
    }
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task Bridge_rejects_invalid_frame_lengths_before_reading_or_allocating_the_body(int length)
    {
        var prefix = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(prefix, length); using var stream = new MemoryStream(prefix);
        await Assert.ThrowsAsync<IOException>(() => CliScriptProtocol.ReadAsync(stream, default));
    }
    [Fact]
    public async Task Missing_permissions_and_invalid_inputs_never_execute_a_script()
    {
        await using var host = new CliProcessHost(); var tool = new CliCSharpScriptTool(host, new ToolRegistry()); var context = Context(); context.AskPermissionCallback = null; context.AskPermissionWithCancellationCallback = null;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tool.ExecuteAsync(Args("return 1;"), context));
        await Assert.ThrowsAsync<ArgumentException>(() => tool.ExecuteAsync(Args("return 1;", timeout: 0), Context()));
    }

    [Fact]
    public async Task Host_shutdown_stops_a_noTimeout_worker_and_waits_for_its_exit()
    {
        var host = new CliProcessHost(); var tool = new CliCSharpScriptTool(host, new ToolRegistry());
        var marker = Path.Combine(_folder, "shutdown.pid");
        try
        {
            var running = tool.ExecuteAsync(Args($"File.WriteAllText({JsonSerializer.Serialize(marker)}, Environment.ProcessId.ToString()); while(true) {{ }}", noTimeout: true), Context());
            await Started(marker); await host.DisposeAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(8)));
            Exited(int.Parse(await File.ReadAllTextAsync(marker)));
        }
        finally { await host.DisposeAsync(); }
    }
    [Fact]
    public async Task Host_bridge_budget_bounds_nested_tool_calls_without_replay()
    {
        await using var host = new CliProcessHost(); var registry = new ToolRegistry(); var count = 0;
        await registry.RegisterAsync(new TestTool("allowed", _ => { count++; return Task.FromResult(new ToolResult { Output = "done" }); }));
        var tool = new CliCSharpScriptTool(host, registry);
        var result = await tool.ExecuteAsync(Args("var tool = await GetService<IToolRegistry>()!.GetToolAsync(\"allowed\"); for(int i=0; i<17; i++) await tool!.ExecuteAsync(\"{}\", Context); return 1;"), Context());
        Assert.False(Payload(result).GetProperty("success").GetBoolean()); Assert.Contains("16 host-tool", Payload(result).GetProperty("error").GetString()); Assert.Equal(16, count);
    }
    [Fact]
    public async Task Worker_crash_is_not_a_result_and_the_next_call_starts_fresh()
    {
        await using var host = new CliProcessHost(); var tool = new CliCSharpScriptTool(host, new ToolRegistry());
        await Assert.ThrowsAnyAsync<IOException>(() => tool.ExecuteAsync(Args("Environment.Exit(9);"), Context()));
        var next = await tool.ExecuteAsync(Args("return 42;"), Context()); Assert.True(Payload(next).GetProperty("success").GetBoolean()); Assert.Equal("42", Payload(next).GetProperty("returnValue").GetString());
    }
    [Fact]
    public async Task Other_live_services_are_an_explicit_worker_contract_error()
    {
        await using var host = new CliProcessHost(); var tool = new CliCSharpScriptTool(host, new ToolRegistry());
        var result = await tool.ExecuteAsync(Args("return GetService<Automaton.Core.Services.IConfigService>();"), Context());
        Assert.False(Payload(result).GetProperty("success").GetBoolean()); Assert.Contains("unavailable inside an isolated CLI script", Payload(result).GetProperty("error").GetString());
    }
    [Fact]
    public void Bridge_payload_serialization_enforces_its_bound_before_building_a_giant_JsonElement()
    {
        Assert.Throws<IOException>(() => CliScriptProtocol.Json(new string('x', CliScriptProtocol.MaximumBytes + 1)));
    }
    private sealed class TestTool(string id, Func<ToolContext, Task<ToolResult>> execute) : ITool
    {
        public string Id => id; public string Description => "Controlled host bridge fixture"; public JsonSchema Parameters { get; } = new() { Type = "object" };
        public Task<ToolResult> ExecuteAsync(string args, ToolContext context) => execute(context);
    }
}
