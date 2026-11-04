using Automaton.Core.Services.Search;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed partial class SearchHistoryPageTests
{
    [Fact]
    public async Task The_application_creates_one_semantic_client_and_disposes_it_after_its_indexer_and_calls_stop()
    {
        var app = NewApplication(); var inner = new EmbeddingLifetimeTests.ProbeEmbedding(); var creates = 0;
        app.InitializeSearchIndex(_shell.Chat, new() { QuietPeriod = TimeSpan.Zero }, () => { creates++; return inner; });
        app.InitializeSearchIndex(_shell.Chat, new() { QuietPeriod = TimeSpan.Zero }, () => throw new Exception("Created a second semantic client"));
        var indexer = Assert.IsType<SearchIndexer>(SearchIndexer.Current);
        var vectors = Assert.IsType<VectorWorker>(indexer.Vectors);
        var client = (IEmbeddingClient)typeof(VectorWorker).GetField("_embeddings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(vectors)!;
        var active = client.EmbedAsync(["hold until app shutdown"], default); await inner.Entered.Task;
        var drain = app.DisposeAsync().AsTask();
        try { await inner.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(drain.IsCompleted); Assert.Equal(0, inner.Disposals); }
        finally { inner.Release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active); await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, creates); Assert.Equal(1, inner.Disposals); Assert.Null(SearchIndexer.Current);
    }
}
