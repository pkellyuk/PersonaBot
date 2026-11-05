using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Microsoft.Extensions.Logging;

namespace Automaton.Cli.Services;

/// <summary>Owns one stateless HTTP pool and drains calls across all lightweight provider handles.</summary>
internal sealed class CliOwnedProviderFactory : IProviderFactory, IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly HttpClient _client;
    private readonly ProviderFactory _inner;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _token;
    private readonly HashSet<Operation> _active = [];
    private bool _closed;
    private Task? _dispose;

    /// <param name="client">Optional test/host client. Ownership transfers to this factory.</param>
    internal CliOwnedProviderFactory(ILoggerFactory loggerFactory, CancellationToken shutdown = default, HttpClient? client = null)
    {
        _client = client ?? CreateClient();
        _inner = new ProviderFactory(loggerFactory, _client);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown); _token = _stop.Token;
    }

    private static HttpClient CreateClient() => new(new CliModelResponseHandler(new SocketsHttpHandler
    {
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 8,
        ConnectTimeout = TimeSpan.FromSeconds(30)
    })) { Timeout = Timeout.InfiniteTimeSpan };

    public IAIProvider CreateProvider(string providerId, ProviderConfig config)
    {
        lock (_sync)
        {
            CheckOpen();
            // Freeze the transport settings for this handle. Later edits select
            // a new handle without mutating credentials or parameters in flight.
            var snapshot = new ProviderConfig
            {
                Type = config.Type, BaseUrl = config.BaseUrl, ApiKey = config.ApiKey,
                RequestParameters = config.RequestParameters?.ToDictionary(pair => pair.Key, pair => pair.Value.Clone()) ?? []
            };
            var provider = _inner.CreateProvider(providerId, snapshot);
            return provider is IExecutionBudgetAwareProvider
                ? new BudgetAware(this, provider)
                : new OwnedProvider(this, provider);
        }
    }

    private void CheckOpen()
    {
        if (_closed) throw new OperationCanceledException("The CLI provider owner has stopped.", _token);
        _token.ThrowIfCancellationRequested();
    }

    private Operation Begin(CancellationToken caller)
    {
        lock (_sync)
        {
            CheckOpen(); caller.ThrowIfCancellationRequested();
            var operation = new Operation(this, caller); _active.Add(operation); return operation;
        }
    }

    private class OwnedProvider(CliOwnedProviderFactory owner, IAIProvider inner) : IAIProvider
    {
        public string Id => inner.Id;
        public async Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            using var operation = owner.Begin(cancellationToken);
            try
            {
                return await inner.GenerateResponseAsync(messages, tools, model, temperature, maxTokens, operation.Token, textDeltaCallback, rawStreamRecorder).ConfigureAwait(false);
            }
            catch (ModelResponseLimitException ex)
            {
                if (ExecutionBudgetScope.Current is CliExecutionBudget budget) budget.ExhaustResponse(ex.Message);
                throw;
            }
        }
    }

    private sealed class BudgetAware(CliOwnedProviderFactory owner, IAIProvider inner) : OwnedProvider(owner, inner), IExecutionBudgetAwareProvider { }

    private sealed class Operation : IDisposable
    {
        private readonly CliOwnedProviderFactory _owner;
        private readonly CancellationTokenSource _lifetime;
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken Token { get; }
        internal Operation(CliOwnedProviderFactory owner, CancellationToken caller)
        { _owner = owner; _lifetime = CancellationTokenSource.CreateLinkedTokenSource(caller, owner._token); Token = _lifetime.Token; }
        public void Dispose()
        {
            _lifetime.Dispose();
            lock (_owner._sync) { Done.TrySetResult(); _owner._active.Remove(this); }
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? completion = null; Task dispose;
        lock (_sync)
        {
            _closed = true;
            if (_dispose == null) { completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _dispose = completion.Task; }
            dispose = _dispose;
        }
        if (completion != null) _ = CloseAsync(completion);
        return new(dispose);
    }

    private async Task CloseAsync(TaskCompletionSource completion)
    {
        var errors = new List<Exception>();
        Task[] active; lock (_sync) active = _active.Select(operation => operation.Done.Task).ToArray();
        try { _stop.Cancel(); } catch (Exception ex) { errors.Add(ex); }
        try { await Task.WhenAll(active).ConfigureAwait(false); } catch (Exception ex) { errors.Add(ex); }
        try { _client.Dispose(); } catch (Exception ex) { errors.Add(ex); }
        _stop.Dispose();
        if (errors.Count == 0) completion.TrySetResult();
        else completion.TrySetException(new AggregateException("CLI provider transport cleanup failed.", errors));
    }
}
