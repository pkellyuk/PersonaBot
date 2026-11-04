using System.Collections.Concurrent;
using Automaton.AI.Interfaces;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class ExecutionBudgetTests
{
    private static Task<AIResponse> Ask(IAIProvider provider, int? output = 20, Action<string>? delta = null) => provider.GenerateResponseAsync([], [], "fixture", maxTokens: output, textDeltaCallback: delta);
    private static ToolContext Context() => new() { Directory = CliTestEnvironment.HomeDirectory };
    [Fact]
    public async Task Root_and_nested_models_share_one_request_limit_and_caught_failures_remain_sticky()
    {
        await using var budget = new CliExecutionBudget(new(2, 8, 1000), default); using var scope = ExecutionBudgetScope.Enter(budget);
        var provider = new Provider((_, _, _) => Task.FromResult(new AIResponse { Text = "answer" })); var guarded = CliBudgetedProvider.Wrap(provider);
        await Ask(guarded);
        var tool = CliBudgetedTool.Wrap(new Tool("review", async _ =>
        {
            await Ask(guarded);
            try { await Ask(guarded); } catch (OperationCanceledException) { }
            return new() { Output = "Must not hide exhaustion" };
        }));
        await Assert.ThrowsAsync<CliExecutionBudgetExceededException>(() => tool.ExecuteAsync("{}", Context()));
        Assert.Equal(2, provider.Calls); Assert.Equal(2, budget.Usage.Requests); Assert.Equal(1, budget.Usage.ToolCalls); Assert.True(budget.Token.IsCancellationRequested);
        await Assert.ThrowsAsync<CliExecutionBudgetExceededException>(() => Ask(guarded)); Assert.Equal(2, provider.Calls);
    }
    [Fact]
    public async Task Concurrent_nested_models_cannot_over_dispatch_the_request_limit()
    {
        await using var budget = new CliExecutionBudget(new(3, 8, 1000), default); using var scope = ExecutionBudgetScope.Enter(budget);
        var provider = new Provider(async (_, _, token) => { await Task.Delay(Timeout.Infinite, token); return new(); }); var guarded = CliBudgetedProvider.Wrap(provider);
        var tasks = Enumerable.Range(0, 12).Select(_ => Task.Run(() => Ask(guarded))).ToArray();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(tasks));
        Assert.Equal(3, provider.Calls); Assert.Equal(3, budget.Usage.Requests); Assert.All(tasks, task => Assert.True(task.IsCompleted));
    }
    [Fact]
    public async Task Streaming_text_is_not_double_counted_and_reasoning_and_tool_arguments_use_the_same_output_limit()
    {
        await using var budget = new CliExecutionBudget(new(4, 8, 12), default); using var scope = ExecutionBudgetScope.Enter(budget);
        var provider = CliBudgetedProvider.Wrap(new Provider((_, delta, _) => { delta?.Invoke("he"); delta?.Invoke("llo"); return Task.FromResult(new AIResponse { Text = "hello" }); }));
        await Ask(provider, delta: _ => { }); Assert.Equal(5, budget.Usage.GeneratedCharacters);
        using var model = budget.BeginModel([], [], 20, default); budget.BeforeModelRequest();
        Assert.Throws<CliExecutionBudgetExceededException>(() => model.Complete(new() { Reasoning = "reason", ToolCalls = [new() { Tool = "t", Arguments = "{}" }] }));
        Assert.Equal(14, budget.Usage.GeneratedCharacters);
    }
    [Fact]
    public async Task Rendered_reasoning_is_not_charged_again_when_the_response_completes()
    {
        const string rendered = "<think>reason</think>answer";
        await using var budget = new CliExecutionBudget(new(4, 8, rendered.Length), default); using var scope = ExecutionBudgetScope.Enter(budget);
        var provider = CliBudgetedProvider.Wrap(new Provider((_, delta, _) => { delta?.Invoke(rendered); return Task.FromResult(new AIResponse { Text = "answer", Reasoning = "reason" }); }));
        await Ask(provider, delta: _ => { }); Assert.Equal(rendered.Length, budget.Usage.GeneratedCharacters);
        Assert.Equal(2 + (rendered.Length + 3) / 4, budget.Usage.EstimatedTokens);
    }
    [Fact]
    public async Task Concurrent_token_reservations_clamp_output_and_reported_usage_releases_unused_reservations()
    {
        await using var budget = new CliExecutionBudget(new(4, 8, 1000, 30), default); using var scope = ExecutionBudgetScope.Enter(budget);
        var caps = new ConcurrentBag<int?>(); var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new Provider(async (cap, _, token) => { caps.Add(cap); if (caps.Count == 2) ready.TrySetResult(); await finish.Task.WaitAsync(token); return new() { Text = "ok", Usage = new() { TotalTokens = 5 } }; });
        var guarded = CliBudgetedProvider.Wrap(provider); var one = Ask(guarded); var two = Ask(guarded); await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains(20, caps); Assert.Contains(6, caps); finish.SetResult(); await Task.WhenAll(one, two);
        Assert.Equal(10, budget.Usage.ReportedTokens); Assert.Equal(0, budget.Usage.EstimatedTokens);
        await Ask(guarded); Assert.Equal(3, provider.Calls); Assert.Equal(15, budget.Usage.ReportedTokens);
    }
    [Fact]
    public async Task Retries_charge_unconfirmed_attempts_and_refuse_a_retry_before_it_can_send()
    {
        await using var budget = new CliExecutionBudget(new(5, 8, 1000, 50), default); using var scope = ExecutionBudgetScope.Enter(budget);
        using var model = budget.BeginModel([], [], 20, default); budget.BeforeModelRequest(); budget.BeforeModelRequest();
        Assert.Equal(22, budget.Usage.UnconfirmedTokens);
        Assert.Throws<CliExecutionBudgetExceededException>(budget.BeforeModelRequest);
        Assert.Equal(2, budget.Usage.Requests); Assert.Equal(44, budget.Usage.UnconfirmedTokens);
    }
    [Fact]
    public async Task Missing_usage_is_estimated_and_actual_usage_above_the_reservation_exhausts_the_budget()
    {
        await using var budget = new CliExecutionBudget(new(5, 8, 1000, 20), default); using var scope = ExecutionBudgetScope.Enter(budget);
        var estimated = CliBudgetedProvider.Wrap(new Provider((_, _, _) => Task.FromResult(new AIResponse { Text = "abcdefgh" })));
        await Ask(estimated, output: 4); Assert.Equal(4, budget.Usage.EstimatedTokens);
        var reported = CliBudgetedProvider.Wrap(new Provider((_, _, _) => Task.FromResult(new AIResponse { Text = "ok", Usage = new() { TotalTokens = 19 } })));
        await Assert.ThrowsAsync<CliExecutionBudgetExceededException>(() => Ask(reported, output: 4)); Assert.Equal(19, budget.Usage.ReportedTokens);
    }
    [Fact]
    public async Task Nested_tools_share_a_limit_and_depth_limit_and_are_guarded_before_side_effects()
    {
        await using var budget = new CliExecutionBudget(new(4, 2, 1000), default); using var scope = ExecutionBudgetScope.Enter(budget);
        var registry = new CliToolRegistry(); var effects = 0;
        await registry.RegisterAsync(new Tool("leaf", _ => { effects++; return Task.FromResult(new ToolResult()); }));
        await registry.RegisterAsync(new Tool("outer", async context => { var leaf = (await registry.GetToolAsync("leaf"))!; await leaf.ExecuteAsync("{}", context); await leaf.ExecuteAsync("{}", context); return new(); }));
        var outer = (await registry.GetToolAsync("outer"))!;
        await Assert.ThrowsAsync<CliExecutionBudgetExceededException>(() => outer.ExecuteAsync("{}", Context()));
        Assert.Equal(1, effects); Assert.Equal(2, budget.Usage.ToolCalls);
    }
    [Fact]
    public async Task Tool_nesting_has_a_separate_bound_even_with_a_large_call_allowance()
    {
        await using var budget = new CliExecutionBudget(new(4, 100, 1000), default); using var scope = ExecutionBudgetScope.Enter(budget); var registry = new CliToolRegistry(); var effects = 0;
        await registry.RegisterAsync(new Tool("recursive", async context => { effects++; return await (await registry.GetToolAsync("recursive"))!.ExecuteAsync("{}", context); }));
        var tool = (await registry.GetToolAsync("recursive"))!; await Assert.ThrowsAsync<CliExecutionBudgetExceededException>(() => tool.ExecuteAsync("{}", Context()));
        Assert.Equal(16, effects); Assert.Equal(16, budget.Usage.ToolCalls);
    }
    [Fact]
    public async Task Budget_disposal_cancels_and_drains_outstanding_calls_and_refuses_late_work()
    {
        var budget = new CliExecutionBudget(new(4, 8, 1000), default); using var scope = ExecutionBudgetScope.Enter(budget);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var left = false;
        var provider = CliBudgetedProvider.Wrap(new Provider(async (_, _, token) => { entered.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); return new(); } finally { left = true; } }));
        var active = Ask(provider); await entered.Task; await budget.DisposeAsync(); Assert.True(left); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Ask(provider)); await budget.DisposeAsync();
    }
    [Fact]
    public async Task Unscoped_calls_and_nested_scope_restoration_retain_their_original_behavior()
    {
        var provider = new Provider((_, _, _) => Task.FromResult(new AIResponse { Text = "unscoped" })); await Ask(CliBudgetedProvider.Wrap(provider)); Assert.Null(ExecutionBudgetScope.Current);
        await using var outer = new CliExecutionBudget(new(4, 8, 1000), default); using (ExecutionBudgetScope.Enter(outer))
        {
            await using var inner = new CliExecutionBudget(new(4, 8, 1000), default); using (ExecutionBudgetScope.Enter(inner)) await Ask(CliBudgetedProvider.Wrap(provider));
            Assert.Same(outer, ExecutionBudgetScope.Current); Assert.Equal(0, outer.Usage.Requests);
        }
        Assert.Null(ExecutionBudgetScope.Current);
    }

    [Fact]
    public async Task Configured_provider_caps_also_apply_to_nested_calls_without_double_accounting()
    {
        await using var budget = new CliExecutionBudget(new(4, 8, 1000), default); using var scope = ExecutionBudgetScope.Enter(budget); int? received = null;
        var provider = new Provider((cap, _, _) => { received = cap; return Task.FromResult(new AIResponse { Text = "bounded" }); });
        var factory = new CliBudgetedProviderFactory(new Factory(provider));
        await Ask(factory.CreateProvider("review", new() { MaxOutputTokens = 7 }), output: 1200);
        Assert.Equal(7, received); Assert.Equal(1, budget.Usage.Requests); Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Stable_tool_wrappers_are_shared_with_the_legacy_static_registry()
    {
        var registry = new CliToolRegistry(); await registry.RegisterAsync(new Tool("stable", _ => Task.FromResult(new ToolResult())));
        var tool = await registry.GetToolAsync("stable"); Assert.Same(tool, await registry.GetToolAsync("stable")); Assert.Same(tool, await ToolRegistry.Current!.GetToolAsync("stable"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Invalid_request_caps_cannot_create_negative_token_reservations(int cap)
    {
        await using var budget = new CliExecutionBudget(new(4, 8, 1000, 100), default);
        Assert.Throws<ArgumentOutOfRangeException>(() => budget.BeginModel([], [], cap, default)); Assert.Equal(0, budget.Usage.Requests);
    }

    [Fact]
    public async Task Direct_tool_invocations_create_a_default_budget_and_cannot_bypass_model_limits()
    {
        Assert.Null(ExecutionBudgetScope.Current); var provider = new Provider((_, _, _) => Task.FromResult(new AIResponse { Text = "ok" })); var guarded = CliBudgetedProvider.Wrap(provider);
        var registry = new CliToolRegistry();
        await registry.RegisterAsync(new Tool("direct", async _ => { for (var i = 0; i < 81; i++) await Ask(guarded); return new(); }));
        var tool = (await registry.GetToolAsync("direct"))!;
        await Assert.ThrowsAsync<CliExecutionBudgetExceededException>(() => tool.ExecuteAsync("{}", Context()));
        Assert.Equal(80, provider.Calls); Assert.Null(ExecutionBudgetScope.Current);
    }

    [Fact]
    public async Task Direct_tool_scopes_observe_application_shutdown_and_preserve_stable_registry_identity()
    {
        using var shutdown = new CancellationTokenSource(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new CliToolRegistry(shutdown.Token);
        await registry.RegisterAsync(new Tool("direct", async context => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, context.CancellationToken); return new(); }));
        var tool = (await registry.GetToolAsync("direct"))!; Assert.Same(tool, await registry.GetToolAsync("direct"));
        var running = tool.ExecuteAsync("{}", Context()); await entered.Task; shutdown.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(3))); Assert.Null(ExecutionBudgetScope.Current);
    }

    [Fact]
    public async Task Wrappers_preserve_remote_invocation_eligibility_without_exposing_local_only_tools()
    {
        using var stop = new CancellationTokenSource(); var registry = new CliToolRegistry(stop.Token);
        await registry.RegisterAsync(new RemoteTool()); await registry.RegisterAsync(new Tool("local", _ => Task.FromResult(new ToolResult())));
        var remote = (await registry.GetToolAsync("remote"))!; Assert.IsAssignableFrom<IRemoteInvokable>(remote);
        Assert.False((await registry.GetToolAsync("local")) is IRemoteInvokable);
        using var replacement = new CancellationTokenSource();
        Assert.IsAssignableFrom<IRemoteInvokable>(CliBudgetedTool.Wrap(remote, replacement.Token));
    }

    private sealed class RemoteTool : ITool, IRemoteInvokable
    { public string Id => "remote"; public string Description => "Remote marker fixture"; public JsonSchema Parameters { get; } = new() { Type = "object" }; public Task<ToolResult> ExecuteAsync(string args, ToolContext context) => Task.FromResult(new ToolResult()); }

    private sealed class Factory(IAIProvider provider) : IProviderFactory { public IAIProvider CreateProvider(string id, Automaton.Core.Models.ProviderConfig config) => provider; }
    private sealed class Provider(Func<int?, Action<string>?, CancellationToken, Task<AIResponse>> generate) : IAIProvider
    {
        public string Id => "budget-fixture"; private int _calls; internal int Calls => _calls;
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model, double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default, Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        { Interlocked.Increment(ref _calls); return generate(maxTokens, textDeltaCallback, cancellationToken); }
    }
    private sealed class Tool(string id, Func<ToolContext, Task<ToolResult>> execute) : ITool
    { public string Id => id; public string Description => "Budget fixture"; public JsonSchema Parameters { get; } = new() { Type = "object" }; public Task<ToolResult> ExecuteAsync(string args, ToolContext context) => execute(context); }
}
