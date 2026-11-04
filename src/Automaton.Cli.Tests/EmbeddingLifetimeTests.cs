using Automaton.Cli.Services;
using Automaton.Core.Services.Search;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class EmbeddingLifetimeTests
{
    [Fact]
    public async Task Embedding_calls_with_no_caller_token_are_cancelled_and_drained_by_the_host_before_client_disposal()
    {
        var host = new CliHostedWork(default); var inner = new ProbeEmbedding(); using var client = new CliEmbeddingClient(inner, host);
        var query = client.EmbedAsync(["held query"], default); await inner.Entered.Task;
        var drain = host.DisposeAsync().AsTask();
        try { await inner.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(drain.IsCompleted); Assert.Equal(0, inner.Disposals); }
        finally { inner.Release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query); await drain.WaitAsync(TimeSpan.FromSeconds(3));
        client.Dispose(); client.Dispose(); Assert.Equal(1, inner.Disposals);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.EmbedAsync(["late"], default));
    }

    [Fact]
    public async Task A_caller_cancel_does_not_dispose_the_shared_embedding_client()
    {
        await using var host = new CliHostedWork(default); var inner = new ProbeEmbedding(); using var client = new CliEmbeddingClient(inner, host); using var caller = new CancellationTokenSource();
        var query = client.EmbedAsync(["held query"], caller.Token); await inner.Entered.Task; caller.Cancel(); inner.Release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query); Assert.Equal(0, inner.Disposals);
        Assert.True(await client.IsAvailableAsync(default));
    }

    internal sealed class ProbeEmbedding : IEmbeddingClient, IDisposable
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Disposals;
        public EmbeddingContract Contract { get; } = new("cli-lifetime-fixture", 2);
        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); return []; }
            finally { Cancelled.TrySetResult(); await Release.Task; }
        }
        public void Dispose() => Disposals++;
    }
}
