using Automaton.Core.Services.Search;

namespace Automaton.Cli.Services;

/// <summary>One CLI-owned embedding client, shared by its reader and owned indexer.</summary>
internal sealed class CliEmbeddingClient(IEmbeddingClient inner, CliHostedWork work) : IEmbeddingClient, IDisposable
{
    private int _disposed;
    public EmbeddingContract Contract => inner.Contract;
    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken) => RunAsync(inner.IsAvailableAsync, cancellationToken);
    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken) =>
        RunAsync(token => inner.EmbedAsync(texts, token), cancellationToken);
    private Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.FromCanceled<T>(new CancellationToken(true));
        return work.RunAsync("CLI embedding request", operation, token);
    }
    /// <summary>The application drains hosted calls and stops its indexer first.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && inner is IDisposable disposable) disposable.Dispose();
    }
}
