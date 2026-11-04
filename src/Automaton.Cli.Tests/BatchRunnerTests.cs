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

public sealed class BatchRunnerTests
{
    private readonly string _stateId = "batch-test-" + Guid.NewGuid().ToString("N");
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "batch", Guid.NewGuid().ToString("N"))).FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();
    private readonly AppConfig _config = new() { Llm = new LlmConfig { Provider = "fake", Model = "model", MaxTokens = 300, Temperature = 0.2 } };

    [Theory]
    [InlineData("text")]
    [InlineData("json")]
    [InlineData("jsonl")]
    public async Task Successful_run_uses_the_shared_processor_without_a_terminal_and_emits_one_result(string format)
    {
        var provider = new Provider((_, delta, _) => { delta?.Invoke("Hello"); return Task.FromResult(new AIResponse { Text = "Hello" }); });
        var result = await Run(provider, options: ["--format", format]);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Hello", result.Answer);
        Assert.Equal(1, provider.Calls);
        if (format == "text") Assert.Equal("Hello" + Environment.NewLine, _stdout.ToString());
        else
        {
            var events = Events();
            Assert.Single(events, item => item.GetProperty("type").GetString() == "result");
            Assert.All(events, item => Assert.Equal(1, item.GetProperty("schemaVersion").GetInt32()));
            if (format == "json") Assert.Single(events);
            else Assert.Contains(events, item => item.GetProperty("type").GetString() == "assistant-delta");
        }
        var saved = Assert.IsType<ConversationState>(await new CliConversationPersistence(_stateId).LoadStateAsync());
        Assert.Equal(_folder, saved.Directory);
        Assert.Single(saved.Messages, message => message.Role == "user");
        Assert.Equal("Hello", saved.Messages.Last().Content);
    }

    [Fact]
    public async Task Unallowed_tool_stops_before_any_side_effect()
    {
        var tool = new Tool("write-test");
        var result = await Run(Calls(tool.Id), tool);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal(0, tool.Calls);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("ask")]
    public async Task Chat_permission_override_does_not_bypass_the_batch_tool_allowlist(string policy)
    {
        _config.PermissionOverride = policy;
        var tool = new Tool("write-test"); var result = await Run(Calls(tool.Id), tool);
        Assert.Equal(3, result.ExitCode); Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public async Task Allowlist_permits_real_tool_permission_checks_and_preserves_results()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder, "sample.txt"), "Actual file content");
        var provider = new Provider((call, _, _) => Task.FromResult(call == 1
            ? new AIResponse { ToolCalls = [new ToolCallRequest { Id = "read-1", Tool = "read", Arguments = "{\"filePath\":\"sample.txt\"}" }] }
            : new AIResponse { Text = "Read complete." }));
        var result = await Run(provider, new ReadTool(), ["--allow-tool", "read"]);
        Assert.Equal(0, result.ExitCode);
        var saved = Assert.IsType<ConversationState>(await new CliConversationPersistence(_stateId).LoadStateAsync());
        Assert.Contains("Actual file content", saved.Messages.Single(message => message.Role == "tool").Content);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task Question_returns_input_required_instead_of_waiting_or_succeeding()
    {
        var result = await Run(Calls("question", "{\"question\":\"Which branch?\"}"), new QuestionTool(new InboxService()), ["--format", "jsonl"]);
        Assert.Equal(4, result.ExitCode);
        Assert.Contains(Events(), item => item.GetProperty("type").GetString() == "input-required");
        Assert.Single(Events(), item => item.GetProperty("type").GetString() == "result");
    }

    [Theory]
    [InlineData("{\"background\":true}")]
    [InlineData("{\"deviceId\":\"peer\"}")]
    public async Task Unsupported_lifetimes_and_remote_targets_fail_before_tool_execution(string args)
    {
        var tool = new Tool("test");
        var result = await Run(Calls(tool.Id, args), tool, ["--allow-tool", "test"]);
        Assert.Equal(5, result.ExitCode);
        Assert.Equal(0, tool.Calls);
    }

    [Theory]
    [InlineData("background_worker")]
    [InlineData("process_status")]
    [InlineData("process_wait")]
    [InlineData("process_cancel")]
    [InlineData("start_automaton")]
    [InlineData("stop_automaton")]
    [InlineData("ui_tree_get")]
    [InlineData("ui_widget_create")]
    [InlineData("ui_widget_update")]
    [InlineData("ui_widget_remove")]
    [InlineData("report_outcome")]
    public async Task Tools_requiring_another_host_are_withheld_and_execution_guarded_even_when_allowlisted(string id)
    {
        var tool = new Tool(id); var command = CliCommandLine.Parse(["run", "Check capability", "--allow-tool", id, "--cwd", _folder]);
        var registry = new ToolRegistry(); await registry.RegisterAsync(tool); var offered = false;
        var provider = new SchemaProvider(schemas => { offered = schemas.ContainsKey(id); return new() { ToolCalls = [new() { Id = "unavailable", Tool = id, Arguments = "{}" }] }; });
        var persistence = new CliConversationPersistence(_stateId); var saved = await persistence.LoadStateAsync();
        using var output = new CliRunOutput("json", _stdout, _stderr);
        var result = await new CliBatchRunner(provider, registry, _config, "Fixture").RunAsync(command, command.Prompt!, persistence, saved, output, default);
        Assert.False(offered); Assert.Equal(5, result.ExitCode); Assert.Equal(0, tool.Calls);
    }

    private sealed class SchemaProvider(Func<Dictionary<string, JsonSchema>, AIResponse> generate) : IAIProvider
    {
        public string Id => "fixture";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model, double? temperature = null,
            int? maxTokens = null, CancellationToken cancellationToken = default, Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
            => Task.FromResult(generate(tools));
    }

    [Fact]
    public async Task Request_budget_cannot_refill_or_replay_completed_work()
    {
        var tool = new Tool("test");
        var provider = Calls(tool.Id);
        var result = await Run(provider, tool, ["--allow-tool", "test", "--max-requests", "1"]);
        Assert.Equal(6, result.ExitCode);
        Assert.Equal(1, tool.Calls);
        Assert.Equal(1, provider.Calls);
    }

    [Theory]
    [InlineData("run_now")]
    [InlineData(" STOP_RUN ")]
    public async Task Calendar_run_controls_cannot_start_or_manage_background_work_in_batch(string action)
    {
        var tool = new Tool("calendar_control");
        var result = await Run(Calls(tool.Id, JsonSerializer.Serialize(new { action, taskId = "any" })), tool, ["--allow-tool", tool.Id]);
        Assert.Equal(5, result.ExitCode); Assert.Equal(0, tool.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Text_budget_covers_streaming_and_non_streaming_providers(bool stream)
    {
        var provider = new Provider((_, delta, _) =>
        {
            if (stream) delta?.Invoke("too much text");
            return Task.FromResult(new AIResponse { Text = "too much text" });
        });
        var result = await Run(provider, options: ["--max-output-chars", "4"]);
        Assert.Equal(6, result.ExitCode);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Cancellation_in_a_tool_saves_uncertain_outcome_and_never_reports_success()
    {
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new Tool("test", async context =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
            return new ToolResult { Output = "Impossible" };
        });
        var running = Run(Calls("test"), tool, ["--allow-tool", "test"], cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancel.Cancel();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(130, result.ExitCode);
        var saved = Assert.IsType<ConversationState>(await new CliConversationPersistence(_stateId).LoadStateAsync());
        Assert.Contains("Outcome unknown", saved.Messages.Single(message => message.Role == "tool").Content);
    }

    [Fact]
    public async Task Timeout_does_not_retry_a_cancelled_provider()
    {
        var provider = new Provider(async (_, _, token) => { await Task.Delay(Timeout.Infinite, token); return new AIResponse(); });
        var result = await Run(provider, options: ["--timeout", "1"]);
        Assert.Equal(124, result.ExitCode);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Application_batch_dispatch_resolves_configured_default_without_starting_the_terminal_or_connections()
    {
        var config = new AppConfig
        {
            DefaultProvider = "mock-default", Llm = new LlmConfig { Provider = "stale-legacy", Model = "stale-model" },
            Providers = new() { ["mock-default"] = new ProviderConfig { Type = "mock", DefaultModel = "correct-model", Enabled = true, MaxOutputTokens = 123 } }
        };
        await using var app = new Automaton.Cli.Services.Application(config);
        var options = CliCommandLine.Parse(["run", "Say hello", "--cwd", _folder, "--format", "json"]);
        using var output = new CliRunOutput("json", _stdout, _stderr);
        var result = await app.RunBatchAsync(options, options.Prompt!, output, _stateId, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Say hello", result.Answer);
        var state = Assert.IsType<ConversationState>(await new CliConversationPersistence(_stateId).LoadStateAsync());
        Assert.Equal("mock-default", state.SelectedProviderKey);
        Assert.Equal("correct-model", state.SelectedModelId);
        Assert.Equal("stale-legacy", config.Llm.Provider); // run overrides are ephemeral
        Assert.Equal("stale-model", config.Llm.Model);
    }

    [Fact]
    public async Task Broken_output_cancels_generation_and_still_preserves_the_conversation()
    {
        var command = CliCommandLine.Parse(["run", "Say hello", "--cwd", _folder, "--format", "jsonl"]);
        var persistence = new CliConversationPersistence(_stateId);
        await persistence.LoadStateAsync();
        using var output = new CliRunOutput("jsonl", new BrokenWriter(), _stderr);
        var provider = new Provider((_, _, _) => throw new InvalidOperationException("Must not start after the output pipe breaks"));
        var result = await new CliBatchRunner(provider, new ToolRegistry(), _config, "Be helpful.")
            .RunAsync(command, command.Prompt!, persistence, null, output, default);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(0, provider.Calls);
        var saved = Assert.IsType<ConversationState>(await persistence.LoadStateAsync());
        Assert.Contains(saved.Messages, message => message.Content == "Say hello");
    }

    private sealed class BrokenWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("Closed pipe");
    }

    [Fact]
    public async Task Resuming_a_project_chat_keeps_its_owner_folder_and_prior_transcript()
    {
        var projectId = Guid.NewGuid().ToString();
        ConfigDatabase.Instance.SaveProject(projectId, "Batch project", _folder);
        var state = new ConversationState
        {
            ProjectId = projectId, Directory = _folder, Worktree = _folder,
            SelectedProviderKey = "test", SelectedModelId = "model",
            Messages = [new Message { Id = Guid.NewGuid().ToString(), Role = "user", Content = "Previous turn" }]
        };
        Assert.True(await new ConversationPersistenceService(_stateId, projectId).SaveStateAsync(state));
        await using var app = new Automaton.Cli.Services.Application(new AppConfig
        {
            DefaultProvider = "test", Providers = new() { ["test"] = new ProviderConfig { Type = "mock", DefaultModel = "model", Enabled = true } }
        });
        var options = CliCommandLine.Parse(["run", "Say hello", "--resume", _stateId]);
        using var output = new CliRunOutput("text", _stdout, _stderr);
        var result = await app.RunBatchAsync(options, options.Prompt!, output, _stateId, default);
        Assert.Equal(0, result.ExitCode);
        var restored = Assert.IsType<ConversationState>(await new CliConversationPersistence(_stateId).LoadStateAsync());
        Assert.Equal(projectId, restored.ProjectId);
        Assert.Equal(_folder, restored.Directory);
        Assert.Contains(restored.Messages, message => message.Content == "Previous turn");
        Assert.Contains(restored.Messages, message => message.Content == "Say hello");
    }

    [Theory]
    [InlineData("--provider", "disabled")]
    [InlineData("--effort", "xhigh")]
    [InlineData("--max-tokens", "1000")]
    public async Task Invalid_explicit_provider_capabilities_fail_before_model_execution(string key, string value)
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig
        {
            DefaultProvider = "test", Providers = new()
            {
                ["test"] = new ProviderConfig { Type = "mock", DefaultModel = "model", Enabled = true, MaxOutputTokens = 100, ReasoningEffortLevels = ["none", "high"] },
                ["disabled"] = new ProviderConfig { Type = "mock", DefaultModel = "bad", Enabled = false }
            }
        });
        var options = CliCommandLine.Parse(["run", "Say hello", "--cwd", _folder, key, value]);
        using var output = new CliRunOutput("text", _stdout, _stderr);
        await Assert.ThrowsAsync<ArgumentException>(() => app.RunBatchAsync(options, options.Prompt!, output, _stateId, default));
        Assert.Null(await new CliConversationPersistence(_stateId).LoadStateAsync());
    }

    private async Task<CliRunResult> Run(Provider provider, ITool? tool = null, string[]? options = null, CancellationToken cancellationToken = default)
    {
        var command = CliCommandLine.Parse(["run", "Please answer this", "--cwd", _folder, .. options ?? []]);
        var registry = new ToolRegistry();
        if (tool != null) await registry.RegisterAsync(tool);
        var persistence = new CliConversationPersistence(_stateId);
        var saved = await persistence.LoadStateAsync();
        using var output = new CliRunOutput(command.Format, _stdout, _stderr);
        var result = await new CliBatchRunner(provider, registry, _config, "Be helpful.").RunAsync(command, command.Prompt!, persistence, saved, output, cancellationToken);
        output.Finish(result);
        output.Finish(result); // exactly one terminal result
        return result;
    }

    private List<JsonElement> Events() => _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToList();
    private static Provider Calls(string tool, string args = "{}") => new((_, _, _) => Task.FromResult(new AIResponse
    { ToolCalls = [new ToolCallRequest { Id = Guid.NewGuid().ToString(), Tool = tool, Arguments = args }] }));

    private sealed class Tool(string id, Func<ToolContext, Task<ToolResult>>? execute = null) : ITool
    {
        public int Calls;
        public string Id => id;
        public string Description => "Test tool";
        public JsonSchema Parameters => new();
        public Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            Calls++;
            return execute?.Invoke(context) ?? Task.FromResult(new ToolResult { Output = "Done" });
        }
    }

    private sealed class Provider(Func<int, Action<string>?, CancellationToken, Task<AIResponse>> generate) : IAIProvider
    {
        public int Calls;
        public string Id => "fake";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
            => generate(++Calls, textDeltaCallback, cancellationToken);
    }
}
