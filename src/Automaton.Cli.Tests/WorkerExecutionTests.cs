using System.Collections.Concurrent;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class WorkerExecutionTests
{
    [Fact]
    public async Task Executor_runs_the_durable_brief_once_with_captured_model_folder_and_budget()
    {
        await using var fixture = new Fixture();
        var worker = await fixture.Start(); await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        var saved = await new CliConversationPersistence(worker.StateId).LoadStateAsync();
        Assert.Equal(CliWorkerStatus.Succeeded, fixture.Snapshot.Status); Assert.True(fixture.Snapshot.Reported);
        Assert.Equal("captured-model", fixture.Provider.Model); Assert.Equal(128, fixture.Provider.Cap); Assert.NotNull(fixture.Provider.Budget);
        Assert.Equal(1, fixture.Provider.Calls); Assert.Equal(1, fixture.Provider.Budget!.Usage.Requests);
        Assert.Equal("captured", fixture.Factory.Key); Assert.Equal("https://captured.invalid", fixture.Factory.Options!.BaseUrl);
        Assert.Single(saved!.Messages, message => message.Role == "user" && message.Content == "Explain a concept");
        Assert.Contains(saved.Messages, message => message.Role == "assistant" && message.Content == "Concept report");
        Assert.Equal(fixture.Parent.Directory, saved.Directory); Assert.False(saved.FullPermissionMode);
        Assert.Equal(fixture.Parent.Owner, Assert.Single(fixture.Reports).Owner);
    }

    [Fact]
    public async Task Admission_copies_provider_configuration_before_foreground_settings_can_change()
    {
        var seed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture(seedGate: seed.Task);
        var start = fixture.Start(); await fixture.Seeding.Task.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Config.Providers["captured"].BaseUrl = "https://changed.invalid";
        fixture.Config.Providers["captured"].Enabled = false; fixture.Config.Llm.Model = "different";
        seed.SetResult(); var worker = await start; await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        Assert.Equal(CliWorkerStatus.Succeeded, fixture.Snapshot.Status); Assert.Equal("https://captured.invalid", fixture.Factory.Options!.BaseUrl);
        Assert.Equal("captured-model", fixture.Provider.Model);
    }

    [Fact]
    public async Task Cancelling_worker_model_drains_then_saves_its_partial_reply_and_never_replays_it()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture();
        fixture.Provider.Generate = async (_, token, delta) =>
        { delta?.Invoke("Partial worker reply"); entered.SetResult(); await Task.Delay(Timeout.Infinite, token); return new(); };
        var worker = await fixture.Start(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(fixture.Workers.IsRunningState(worker.StateId)); Assert.True(fixture.Workers.Stop(fixture.Parent.Owner, worker.Id));
        await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(CliWorkerStatus.Stopped, fixture.Snapshot.Status); Assert.False(fixture.Workers.IsRunningState(worker.StateId));
        var saved = await new CliConversationPersistence(worker.StateId).LoadStateAsync();
        Assert.Contains(saved!.Messages, message => message.Content.Contains("Partial worker reply")); Assert.Equal(1, fixture.Provider.Calls);
        Assert.Equal(CliWorkerStatus.Stopped, Assert.Single(fixture.Reports).Status);
    }

    [Theory]
    [InlineData("ui_widget_create")]
    [InlineData("webview_open")]
    [InlineData("start_automaton")]
    [InlineData("manage_chats")]
    [InlineData("background_worker")]
    public async Task Filtered_tools_cannot_execute_even_if_a_model_calls_them_anyway(string id)
    {
        await using var fixture = new Fixture(); var tool = new Probe(id); await fixture.Tools.RegisterAsync(tool);
        fixture.Provider.Generate = (call, _, _) => Task.FromResult(call == 1 ? new AIResponse
        { ToolCalls = [new() { Id = "forbidden", Tool = id, Arguments = "{}" }] } : new AIResponse { Text = "That control is unavailable" });
        var worker = await fixture.Start(); await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        Assert.Equal(0, tool.Effects); Assert.DoesNotContain(id, fixture.Provider.Schemas!);
        var saved = await new CliConversationPersistence(worker.StateId).LoadStateAsync();
        Assert.Contains(saved!.Messages, message => message.Role == "tool" && message.Content.Contains("unavailable"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_permission_callback_is_used_without_forcing_full(bool full)
    {
        await using var fixture = new Fixture(); fixture.Parent = fixture.Parent with { FullPermission = full };
        var asked = 0; bool? captured = null;
        fixture.Permission = (run, _, _) => { asked++; captured = run.Seed.FullPermissionMode; throw new UnauthorizedAccessException("Fixture denial"); };
        var tool = new Probe("permission_fixture", async context => await context.AskPermissionCallback!(new() { Permission = "fixture" }));
        await fixture.Tools.RegisterAsync(tool);
        fixture.Provider.Generate = (call, _, _) => Task.FromResult(call == 1 ? new AIResponse
        { ToolCalls = [new() { Id = "ask", Tool = tool.Id, Arguments = "{}" }] } : new AIResponse { Text = "The permission was denied" });
        var worker = await fixture.Start(); await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        Assert.Equal(1, asked); Assert.Equal(full, captured); Assert.Equal(0, tool.Effects);
        var saved = await new CliConversationPersistence(worker.StateId).LoadStateAsync(); Assert.Equal(full, saved!.FullPermissionMode);
    }

    [Fact]
    public async Task Nested_registry_calls_are_guarded_inside_the_worker_budget()
    {
        await using var fixture = new Fixture(); var forbidden = new Probe("stop_automaton"); await fixture.Tools.RegisterAsync(forbidden);
        var nested = new Probe("nested_fixture", async context =>
        { var tool = await new CliBudgetedRegistry(fixture.Tools).GetToolAsync(forbidden.Id); await tool!.ExecuteAsync("{}", context); });
        await fixture.Tools.RegisterAsync(nested);
        fixture.Provider.Generate = (call, _, _) => Task.FromResult(call == 1 ? new AIResponse
        { ToolCalls = [new() { Id = "nested", Tool = nested.Id, Arguments = "{}" }] } : new AIResponse { Text = "Owner control was unavailable" });
        var worker = await fixture.Start(); await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        Assert.Equal(0, forbidden.Effects); Assert.Equal(0, nested.Effects);
    }

    [Fact]
    public async Task Unanswered_worker_question_is_not_invented_or_counted_as_success()
    {
        await using var fixture = new Fixture(); var asked = 0;
        fixture.Question = (_, _, _) => { asked++; return Task.FromResult(QuestionResponse.Unanswered()); };
        var tool = new Probe("question_fixture", async context => { await context.AskQuestionCallback!(new() { Question = "Which folder?" }); });
        await fixture.Tools.RegisterAsync(tool);
        fixture.Provider.Generate = (call, _, _) => Task.FromResult(call == 1 ? new AIResponse
        { ToolCalls = [new() { Id = "question", Tool = tool.Id, Arguments = "{}" }] } : new AIResponse { Text = "No answer" });
        var worker = await fixture.Start(); await fixture.Workers.WaitAsync(fixture.Parent.Owner, worker.Id);
        Assert.Equal(1, asked); Assert.Equal(CliWorkerStatus.Failed, fixture.Snapshot.Status);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly AppConfig Config = new() { DefaultProvider = "captured", Llm = new() { Provider = "captured", Model = "captured-model", ContextLimitTokens = 32768 },
            Providers = new() { ["captured"] = new() { Type = "mock", IsCloud = true, DefaultModel = "captured-model", BaseUrl = "https://captured.invalid", MaxOutputTokens = 128 } } };
        internal CliWorkerParent Parent;
        internal readonly Provider Provider = new(); internal readonly Factory Factory;
        internal readonly ToolRegistry Tools = new(); internal readonly CliWorkers Workers;
        internal readonly ConcurrentQueue<CliWorkerReport> Reports = new();
        internal readonly TaskCompletionSource Seeding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<CliWorkerRun, PermissionRequest, CancellationToken, Task> Permission = (_, _, _) => Task.CompletedTask;
        internal Func<CliWorkerRun, QuestionRequest, CancellationToken, Task<QuestionResponse>> Question = (_, _, _) => Task.FromResult(QuestionResponse.Unanswered());
        private readonly CliHostedWork _work = new(default); private readonly List<string> _states = [];
        internal CliWorkerSnapshot Snapshot => Assert.Single(Workers.ForOwner(Parent.Owner));
        internal Fixture(Task? seedGate = null)
        {
            Factory = new(Provider);
            Parent = new(new("cli-executor-parent-" + Guid.NewGuid().ToString("N")), "Parent", Environment.CurrentDirectory, Environment.CurrentDirectory,
                "captured", "captured-model", null, false, true, "Original instructions", new() { ContextLimitTokens = 32768 }) { Configuration = Config };
            var executor = new CliWorkerExecutor(Factory, Tools, (run, request, token) => Permission(run, request, token), (run, request, token) => Question(run, request, token));
            Workers = new(_work, default, async (run, token) =>
            { _states.Add(run.StateId); Seeding.TrySetResult(); if (seedGate != null) await seedGate.WaitAsync(token); await executor.SeedAsync(run, token); },
                executor.ExecuteAsync, (report, _) => { Reports.Enqueue(report); return Task.CompletedTask; });
        }
        internal Task<CliWorkerSnapshot> Start() => Workers.StartAsync(Parent, "Concept", "Explain a concept", default);
        public async ValueTask DisposeAsync()
        { await Workers.DisposeAsync(); await _work.DisposeAsync(); foreach (var id in _states) new ConversationPersistenceService(id).DeleteStateAndArchives(); }
    }
    private sealed class Factory(Provider provider) : IProviderFactory
    {
        internal string? Key; internal ProviderConfig? Options;
        public IAIProvider CreateProvider(string providerId, ProviderConfig config) { Key = providerId; Options = config; return provider; }
    }
    private sealed class Provider : IAIProvider
    {
        public string Id => "fixture"; internal int Calls; internal string? Model; internal int? Cap;
        internal CliExecutionBudget? Budget; internal string[]? Schemas;
        internal Func<int, CancellationToken, Action<string>?, Task<AIResponse>> Generate = (_, _, _) => Task.FromResult(new AIResponse { Text = "Concept report" });
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default, Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        { Model = model; Cap = maxTokens; Budget = (CliExecutionBudget?)ExecutionBudgetScope.Current; Schemas = tools.Keys.ToArray(); return Generate(++Calls, cancellationToken, textDeltaCallback); }
    }
    private sealed class Probe(string id, Func<ToolContext, Task>? action = null) : ITool
    {
        internal int Effects; public string Id => id; public string Description => "Fixture"; public JsonSchema Parameters => new();
        public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        { if (action != null) await action(context); Effects++; return new() { Output = "Fixture result" }; }
    }
}
