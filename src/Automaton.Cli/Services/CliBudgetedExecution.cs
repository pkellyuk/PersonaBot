using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;

namespace Automaton.Cli.Services;

internal sealed class CliBudgetedProvider(IAIProvider inner) : IAIProvider, IExecutionBudgetAwareProvider
{
    internal static IAIProvider Wrap(IAIProvider provider) => provider is IExecutionBudgetAwareProvider ? provider : new CliBudgetedProvider(provider);
    public string Id => inner.Id;
    public async Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
        double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
        Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
    {
        var budget = ExecutionBudgetScope.Current;
        if (budget == null) return await inner.GenerateResponseAsync(messages, tools, model, temperature, maxTokens, cancellationToken, textDeltaCallback, rawStreamRecorder).ConfigureAwait(false);
        using var accounting = budget.BeginModel(messages, tools, maxTokens, cancellationToken);
        accounting.Token.ThrowIfCancellationRequested(); budget.BeforeModelRequest();
        var response = await inner.GenerateResponseAsync(messages, tools, model, temperature, accounting.MaximumOutputTokens, accounting.Token,
            textDeltaCallback == null ? null : text => { accounting.AddDelta(text); textDeltaCallback(text); }, rawStreamRecorder).ConfigureAwait(false);
        accounting.Complete(response); return response;
    }
}

internal sealed class CliBudgetedProviderFactory(IProviderFactory inner) : IProviderFactory
{
    public IAIProvider CreateProvider(string providerId, ProviderConfig config)
    {
        ExecutionBudgetScope.Current?.Check();
        if (config.MaxOutputTokens is <= 0) throw new ArgumentException("Provider output limit must be positive when configured.");
        var provider = CliBudgetedProvider.Wrap(inner.CreateProvider(providerId, config));
        return config.MaxOutputTokens is int cap ? new ConfiguredProvider(provider, cap) : provider;
    }
    private sealed class ConfiguredProvider(IAIProvider inner, int cap) : IAIProvider, IExecutionBudgetAwareProvider
    {
        public string Id => inner.Id;
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model, double? temperature = null,
            int? maxTokens = null, CancellationToken cancellationToken = default, Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null) =>
            inner.GenerateResponseAsync(messages, tools, model, temperature, Math.Min(maxTokens ?? cap, cap), cancellationToken, textDeltaCallback, rawStreamRecorder);
    }
}

internal class CliBudgetedTool(ITool inner, CancellationToken shutdown = default, CliHostedWork? workHost = null) : ITool
{
    private readonly CancellationToken _shutdown = shutdown;
    private readonly ITool _inner = inner;
    private readonly CliHostedWork? _workHost = workHost;
    internal static ITool Wrap(ITool tool, CancellationToken shutdown = default, CliHostedWork? workHost = null)
    {
        if (tool is not CliBudgetedTool existing) return Create(tool, shutdown, workHost);
        var stop = shutdown.CanBeCanceled ? shutdown : existing._shutdown;
        var host = workHost ?? existing._workHost;
        return existing._shutdown == stop && ReferenceEquals(existing._workHost, host) ? existing : Create(existing._inner, stop, host);
    }
    private static CliBudgetedTool Create(ITool tool, CancellationToken shutdown, CliHostedWork? host) => tool is IRemoteInvokable ? new Remote(tool, shutdown, host) : new CliBudgetedTool(tool, shutdown, host);
    private sealed class Remote(ITool tool, CancellationToken shutdown, CliHostedWork? host) : CliBudgetedTool(tool, shutdown, host), IRemoteInvokable { }
    public string Id => _inner.Id;
    public string Description => _inner.Description;
    public JsonSchema Parameters => _inner.Parameters;
    public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
    {
        _shutdown.ThrowIfCancellationRequested(); context.CancellationToken.ThrowIfCancellationRequested();
        if (ExecutionBudgetScope.Current is not CliExecutionBudget budget)
        {
            return _workHost == null
                ? await ExecuteOwnedAsync(args, context, context.CancellationToken).ConfigureAwait(false)
                : await _workHost.RunAsync("direct tool " + Id, token => ExecuteOwnedAsync(args, context, token), context.CancellationToken).ConfigureAwait(false);
        }
        using var operation = budget.EnterTool(Id, args);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, budget.Token, _shutdown);
        var scoped = context.WithCancellation(lifetime.Token);
        if (context.AskPermissionWithCancellationCallback != null) scoped.AskPermissionCallback = request => context.AskPermissionWithCancellationCallback(request, lifetime.Token);
        if (context.AskQuestionWithCancellationCallback != null) scoped.AskQuestionCallback = request => context.AskQuestionWithCancellationCallback(request, lifetime.Token);
        var result = await _inner.ExecuteAsync(args, scoped).ConfigureAwait(false);
        budget.Check(); return result;
    }

    private async Task<ToolResult> ExecuteOwnedAsync(string args, ToolContext context, CancellationToken token)
    {
        using var ownedLifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown);
        await using var owned = new CliExecutionBudget(CliExecutionLimits.Interactive, ownedLifetime.Token);
        using var scope = ExecutionBudgetScope.Enter(owned);
        try
        {
            var result = await ExecuteAsync(args, context.WithCancellation(owned.Token)).ConfigureAwait(false); owned.Check();
            if (owned.HasOutstandingOperations) throw new InvalidOperationException("Managed operations were still running when the tool returned.");
            return result;
        }
        catch (Exception) when (owned.Failure != null) { throw owned.Failure; }
    }
}

/// <summary>Stores stable wrapper identities so connection cleanup and the shared static registry agree.</summary>
internal sealed class CliToolRegistry(CancellationToken shutdown = default, CliHostedWork? workHost = null) : IToolRegistry
{
    private readonly ToolRegistry _inner = new();
    internal ITool Prepare(ITool tool) => CliBudgetedTool.Wrap(tool, shutdown, workHost);
    public Task RegisterAsync(ITool tool) => _inner.RegisterAsync(Prepare(tool));
    public Task<bool> UnregisterAsync(string toolId) => _inner.UnregisterAsync(toolId);
    public Task<ITool?> GetToolAsync(string toolId) => _inner.GetToolAsync(toolId);
    public Task<List<string>> GetToolIdsAsync() => _inner.GetToolIdsAsync();
    public Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null) => _inner.GetToolDefinitionsAsync(model, agent);
}

/// <summary>Applies guards to injected test/custom registries without changing their stored identities.</summary>
internal sealed class CliBudgetedRegistry(IToolRegistry inner) : IToolRegistry
{
    public Task RegisterAsync(ITool tool) => inner.RegisterAsync(CliBudgetedTool.Wrap(tool));
    public Task<bool> UnregisterAsync(string toolId) => inner.UnregisterAsync(toolId);
    public async Task<ITool?> GetToolAsync(string toolId) { var tool = await inner.GetToolAsync(toolId).ConfigureAwait(false); return tool == null ? null : CliBudgetedTool.Wrap(tool); }
    public Task<List<string>> GetToolIdsAsync() => inner.GetToolIdsAsync();
    public Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null) => inner.GetToolDefinitionsAsync(model, agent);
}
