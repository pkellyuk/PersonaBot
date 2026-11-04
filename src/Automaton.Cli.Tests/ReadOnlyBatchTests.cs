using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class ReadOnlyBatchTests : IDisposable
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "read-only", Guid.NewGuid().ToString("N"))).FullName;
    private readonly string _state = "read-only-" + Guid.NewGuid().ToString("N");
    private readonly CliToolRegistry _registry = new();
    private readonly AppConfig _config = new() { PermissionOverride = "all", Llm = new() { Provider = "fixture", Model = "offline", MaxTokens = 200 } };
    private readonly StringWriter _output = new();
    public void Dispose() => new ConversationPersistenceService(_state).DeleteStateAndArchives();
    private async Task<CliRunResult> Run(Provider provider, bool readOnly = true, string[]? allow = null, string[]? attachments = null)
    {
        var command = new CliCommandLine { Command = "run", Prompt = "Review the fixture", Cwd = _folder, Format = "json", ReadOnly = readOnly,
            AllowedTools = (allow ?? ["read", "glob"]).ToHashSet(StringComparer.Ordinal), Attachments = attachments ?? [] };
        var store = new CliConversationPersistence(_state); var saved = await store.LoadStateAsync();
        using var output = new CliRunOutput("json", _output, new StringWriter());
        var result = await new CliBatchRunner(provider, _registry, _config, "Fixture instructions").RunAsync(command, command.Prompt, store, saved, output, default);
        output.Finish(result); return result;
    }
    private static AIResponse Call(string id, string args = "{}") => new() { ToolCalls = [new() { Id = "fixture-call", Tool = id, Arguments = args }] };

    [Theory]
    [InlineData("run", "Review", "--read-only", "--read-only")]
    [InlineData("chat", "--read-only", "--read-only")]
    [InlineData("run", "Review", "--read-only", "--allow-tool", "write")]
    [InlineData("run", "Review", "--read-only", "--allow-tool", "mcp_fixture_read")]
    [InlineData("chat", "--read-only", "--mcp", "fixture")]
    [InlineData("run", "Review", "--mcp", "fixture", "--read-only")]
    public void Invalid_or_conflicting_read_only_options_are_refused_before_startup(params string[] args)
        => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));

    [Fact]
    public void Read_only_flags_compose_with_existing_chat_and_batch_options()
    {
        Assert.True(CliCommandLine.Parse(["chat", "--read-only", "--resume", "saved"]).ReadOnly);
        var run = CliCommandLine.Parse(["run", "Review", "--read-only", "--allow-tool", "read,glob", "--format", "json"]);
        Assert.True(run.ReadOnly); Assert.Equal("json", run.Format); Assert.Equal(2, run.AllowedTools.Count);
    }

    [Theory]
    [InlineData("{\"deviceId\":\"peer\"}")]
    [InlineData("{\"DEVICEID\":\"peer\"}")]
    [InlineData("{\"deviceId\":\"\",\"DeviceId\":\"peer\"}")]
    [InlineData("{\"deviceId\":123}")]
    [InlineData("[]")]
    [InlineData("{broken")]
    public void Read_only_local_tools_cannot_smuggle_remote_or_malformed_arguments(string arguments)
        => Assert.Throws<CliReadOnlyViolationException>(() => CliReadOnlyPolicy.Check("read", arguments));

    [Fact]
    public void Safe_schemas_remove_remote_controls_without_mutating_the_original_registry_schema()
    {
        var original = new ReadTool().Parameters; original.RawSchema = JsonSerializer.SerializeToElement(new { properties = new { deviceId = new { type = "string" } } });
        var before = JsonSerializer.Serialize(original);
        var filtered = CliReadOnlyPolicy.Schemas(new() { ["read"] = original, ["write"] = new() });
        Assert.Single(filtered); Assert.DoesNotContain("deviceId", filtered["read"].Properties.Keys); Assert.Contains("filePath", filtered["read"].Required);
        Assert.Null(filtered["read"].RawSchema);
        Assert.Equal(before, JsonSerializer.Serialize(original)); CliReadOnlyPolicy.Check("read", "{\"deviceId\":null}");
    }

    [Fact]
    public async Task Read_only_run_reads_real_files_and_saves_its_result_without_persisting_a_stale_system_policy()
    {
        var path = Path.Combine(_folder, "source.txt"); await File.WriteAllTextAsync(path, "Existing source");
        await _registry.RegisterAsync(new ReadTool()); await _registry.RegisterAsync(new GlobTool()); await _registry.RegisterAsync(new WriteTool());
        var provider = new Provider((call, _, _) => call == 1 ? Call("read", "{\"filePath\":\"source.txt\"}") : new() { Text = "Reviewed source" });
        var result = await Run(provider); Assert.Equal(0, result.ExitCode); Assert.True(result.ReadOnly); Assert.Equal(2, provider.Calls);
        Assert.DoesNotContain("write", provider.Offered); Assert.Contains("read", provider.Offered); Assert.False(provider.ReadSchemaHasRemote);
        Assert.True(provider.SawPolicy); Assert.Equal("Existing source", await File.ReadAllTextAsync(path));
        var saved = (await new CliConversationPersistence(_state).LoadStateAsync())!;
        Assert.Contains(saved.Messages, message => message.Role == "tool" && message.Content.Contains("Existing source"));
        Assert.DoesNotContain(saved.Messages, message => message.Content.Contains(CliReadOnlyPolicy.PromptMarker));
        Assert.True(JsonDocument.Parse(_output.ToString()).RootElement.GetProperty("readOnly").GetBoolean());
    }

    [Fact]
    public async Task Runtime_write_guard_cannot_be_overridden_by_FULL_settings_or_an_allowlist()
    {
        await _registry.RegisterAsync(new WriteTool());
        var path = Path.Combine(_folder, "must-not-write.txt");
        var provider = new Provider((_, _, _) => Call("write", JsonSerializer.Serialize(new { filePath = path, content = "Forbidden" })));
        // A direct caller bypassing parser validation still cannot weaken the execution guard.
        var result = await Run(provider, allow: ["write"]); Assert.Equal(3, result.ExitCode); Assert.True(result.ReadOnly);
        Assert.Equal(1, provider.Calls); Assert.False(File.Exists(path)); Assert.DoesNotContain("write", provider.Offered);
        Assert.Contains("Read-only", result.Error);
    }

    [Fact]
    public async Task A_caught_nested_write_denial_stops_the_run_before_followup_model_work()
    {
        var effects = 0;
        await _registry.RegisterAsync(new Probe("write", _ => { effects++; return Task.FromResult(new ToolResult()); }));
        await _registry.RegisterAsync(new Probe("read", async context =>
        {
            try { await (await _registry.GetToolAsync("write"))!.ExecuteAsync("{}", context); } catch (Exception) { }
            return new() { Output = "Cannot hide denial" };
        }));
        var provider = new Provider((_, _, _) => Call("read")); var result = await Run(provider, allow: ["read", "write"]);
        Assert.Equal(3, result.ExitCode); Assert.Equal(0, effects); Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Binary_attachment_staging_is_refused_before_a_model_request_or_workspace_directory_write()
    {
        var path = Path.Combine(_folder, "input.bin"); await File.WriteAllBytesAsync(path, [0, 1, 2, 3]);
        var provider = new Provider((_, _, _) => new() { Text = "Must not run" });
        var result = await Run(provider, attachments: [path]); Assert.Equal(3, result.ExitCode); Assert.True(result.ReadOnly);
        Assert.Equal(0, provider.Calls); Assert.Equal(new[] { path }, Directory.GetFileSystemEntries(_folder));
    }

    [Fact]
    public async Task A_standard_resume_can_write_after_review_without_inheriting_a_temporary_system_policy()
    {
        var first = new Provider((_, _, _) => new() { Text = "Review completed" }); Assert.Equal(0, (await Run(first)).ExitCode);
        var path = Path.Combine(_folder, "authorized.txt"); await _registry.RegisterAsync(new WriteTool());
        var next = new Provider((call, _, _) => call == 1 ? Call("write", JsonSerializer.Serialize(new { filePath = path, content = "Authorized" })) : new() { Text = "Change completed" });
        var result = await Run(next, readOnly: false, allow: ["write"]); Assert.Equal(0, result.ExitCode); Assert.False(result.ReadOnly);
        Assert.False(next.SawPolicy); Assert.Equal("Authorized", await File.ReadAllTextAsync(path));
    }

    internal sealed class Provider(Func<int, List<Message>, Dictionary<string, JsonSchema>, AIResponse> generate) : IAIProvider
    {
        internal int Calls; internal bool SawPolicy, ReadSchemaHasRemote; internal HashSet<string> Offered = [];
        internal List<Message> LastMessages = [];
        public string Id => "fixture";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model, double? temperature = null,
            int? maxTokens = null, CancellationToken cancellationToken = default, Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            cancellationToken.ThrowIfCancellationRequested(); Calls++; Offered.UnionWith(tools.Keys);
            LastMessages = messages.Select(message => new Message { Role = message.Role, Content = message.Content }).ToList();
            SawPolicy |= messages.Any(message => message.Role == "system" && message.Content.Contains(CliReadOnlyPolicy.PromptMarker));
            ReadSchemaHasRemote |= tools.TryGetValue("read", out var schema) && schema.Properties.ContainsKey("deviceId");
            return Task.FromResult(generate(Calls, messages, tools));
        }
    }
    private sealed class Probe(string id, Func<ToolContext, Task<ToolResult>> execute) : ITool
    {
        public string Id => id; public string Description => "Fixture"; public JsonSchema Parameters => new();
        public Task<ToolResult> ExecuteAsync(string args, ToolContext context) => execute(context);
    }
}
