using System.Net;
using System.Text;
using Automaton.AI.Providers;
using Automaton.AI.Services;
using Automaton.Cli.Services;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class ModelResponseLimitTests
{
    private static readonly CliModelResponseLimits Limits = new(256, 16, TimeSpan.FromSeconds(5));
    private const string Reply = "data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}\n\ndata: [DONE]\n";
    private static HttpClient Client(HttpContent content, CliModelResponseLimits? limits = null) =>
        new(new CliModelResponseHandler(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content })), limits ?? Limits));

    [Fact]
    public async Task Declared_oversize_is_rejected_before_read_and_disposes_content()
    {
        var content = new ProbeContent(new MemoryStream(new byte[257]), 257);
        using var client = Client(content);
        var error = await Assert.ThrowsAsync<ModelResponseLimitException>(() => client.GetAsync("http://fixture/"));
        Assert.False(TransientErrorPolicy.IsTransientException(error));
        Assert.Equal(0, content.Opens); Assert.True(content.Disposed);
    }

    [Theory]
    [InlineData(HttpCompletionOption.ResponseContentRead)]
    [InlineData(HttpCompletionOption.ResponseHeadersRead)]
    public async Task Undeclared_body_limit_covers_buffering_and_streaming(HttpCompletionOption completion)
    {
        var content = new ProbeContent(new MemoryStream(new byte[257]));
        using var client = Client(content);
        if (completion == HttpCompletionOption.ResponseContentRead)
            await Assert.ThrowsAsync<ModelResponseLimitException>(() => client.GetAsync("http://fixture/", completion));
        else
        {
            using var response = await client.GetAsync("http://fixture/", completion);
            var stream = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[17];
            for (var i = 0; i < 15; i++) Assert.Equal(17, await stream.ReadAsync(buffer));
            var failure = await Assert.ThrowsAsync<ModelResponseLimitException>(() => stream.ReadAsync(buffer).AsTask());
            Assert.Same(failure, await Assert.ThrowsAsync<ModelResponseLimitException>(() => stream.ReadAsync(buffer).AsTask()));
        }
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task Exact_body_limit_and_copied_headers_are_preserved()
    {
        using var client = Client(new StringContent(new string('a', 256), Encoding.UTF8, "application/json"));
        using var response = await client.GetAsync("http://fixture/");
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(256, (await response.Content.ReadAsStringAsync()).Length);
    }

    [Theory]
    [InlineData("1234567890123456\r1234567890123456\n1234567890123456\r\n", false)]
    [InlineData("12345678901234567\n", true)]
    public async Task Sse_line_limit_handles_fragmented_cr_lf_and_exact_boundary(string body, bool exceeds)
    {
        var content = new ProbeContent(new FragmentStream(Encoding.UTF8.GetBytes(body)));
        content.Headers.ContentType = new("text/event-stream");
        using var client = Client(content);
        if (exceeds) await Assert.ThrowsAsync<ModelResponseLimitException>(() => client.GetStringAsync("http://fixture/"));
        else Assert.Equal(body, await client.GetStringAsync("http://fixture/"));
    }

    [Fact]
    public async Task Provider_stream_marker_enforces_line_limit_despite_wrong_content_type_without_retry()
    {
        var sends = 0;
        using var client = new HttpClient(new CliModelResponseHandler(new Handler((request, _) =>
        {
            sends++; Assert.True(request.Options.TryGetValue(ModelResponsePolicy.StreamingResponse, out var streaming) && streaming);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") });
        }), Limits));
        var provider = new LlamaCppHttpProvider(client, "http://fixture/v1", null);
        var error = await Assert.ThrowsAsync<ModelResponseLimitException>(() => provider.GenerateResponseAsync([], [], "fixture", textDeltaCallback: _ => { }));
        Assert.Contains("line", error.Message); Assert.Equal(1, sends);
    }

    [Fact]
    public async Task Body_duration_is_non_transient_while_caller_cancel_is_cancellation()
    {
        using (var client = Client(new ProbeContent(new WaitingStream()), Limits with { Duration = TimeSpan.FromMilliseconds(100) }))
        {
            var error = await Assert.ThrowsAsync<ModelResponseLimitException>(() => client.GetStringAsync("http://fixture/"));
            Assert.False(TransientErrorPolicy.IsTransientException(error));
        }
        using (var client = Client(new ProbeContent(new WaitingStream())))
        using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetStringAsync("http://fixture/", cancellation.Token));
    }

    [Fact]
    public async Task Header_duration_is_also_non_transient()
    {
        using var client = new HttpClient(new CliModelResponseHandler(new Handler(async (_, token) =>
        { await Task.Delay(Timeout.Infinite, token); return new(); }), Limits with { Duration = TimeSpan.FromMilliseconds(100) }));
        var error = await Assert.ThrowsAsync<ModelResponseLimitException>(() => client.GetAsync("http://fixture/"));
        Assert.False(TransientErrorPolicy.IsTransientException(error));
    }

    [Fact]
    public async Task Recorder_limit_propagates_through_provider_and_exhausts_root_budget()
    {
        await using var owner = new CliOwnedProviderFactory(NullLoggerFactory.Instance, client: Client(new StringContent(Reply), Limits with { LineBytes = 128 }));
        var provider = owner.CreateProvider("fixture", new() { Type = "openai-compatible", BaseUrl = "http://fixture/v1" });
        await using var budget = new CliExecutionBudget(new(4, 8, 1000), default);
        using var scope = ExecutionBudgetScope.Enter(budget);
        var recorder = new RawStreamRecorder(8, 10);
        await Assert.ThrowsAsync<CliExecutionBudgetExceededException>(() => provider.GenerateResponseAsync([], [], "fixture", textDeltaCallback: _ => { }, rawStreamRecorder: recorder));
        Assert.NotNull(budget.Failure); Assert.True(budget.Token.IsCancellationRequested); Assert.Empty(recorder.Lines);
        Assert.Throws<CliExecutionBudgetExceededException>(() => budget.Check());
    }

    [Fact]
    public void Recorder_counts_blank_lines_and_shared_rounds_and_keeps_legacy_default()
    {
        var recorder = new RawStreamRecorder(4, 3);
        recorder.RecordLine("ab"); recorder.RecordLine(""); recorder.RecordLine("cd");
        var error = Assert.Throws<ModelResponseLimitException>(() => recorder.RecordLine(""));
        Assert.Same(error, Assert.Throws<ModelResponseLimitException>(() => recorder.RecordLine("x")));
        Assert.Equal(3, recorder.Lines.Count);
        var characters = new RawStreamRecorder(4, 10); characters.RecordLine("abcd");
        Assert.Throws<ModelResponseLimitException>(() => characters.RecordLine("e"));
        var legacy = new RawStreamRecorder(); for (var i = 0; i < 20; i++) legacy.RecordLine("hello");
        Assert.Equal(20, legacy.Lines.Count);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
    private sealed class ProbeContent(Stream stream, long? length = null) : HttpContent
    {
        internal int Opens;
        internal bool Disposed;
        protected override bool TryComputeLength(out long value) { value = length ?? 0; return length.HasValue; }
        protected override Task SerializeToStreamAsync(Stream destination, TransportContext? context) => stream.CopyToAsync(destination);
        protected override Task<Stream> CreateContentReadStreamAsync() { Opens++; return Task.FromResult(stream); }
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); return CreateContentReadStreamAsync(); }
        protected override void Dispose(bool disposing) { if (disposing) { Disposed = true; stream.Dispose(); } base.Dispose(disposing); }
    }
    private sealed class FragmentStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], token);
    }
    private sealed class WaitingStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { await Task.Delay(Timeout.Infinite, token); return 0; }
    }
}
