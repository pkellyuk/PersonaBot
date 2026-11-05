using System.Net;
using Automaton.Core.Streaming;

namespace Automaton.Cli.Services;

internal sealed record CliModelResponseLimits(long BodyBytes, int LineBytes, TimeSpan Duration)
{
    internal static readonly CliModelResponseLimits Default = new(64L * 1024 * 1024, 32 * 1024 * 1024, TimeSpan.FromMinutes(20));
}

/// <summary>Bounds consumed response bytes, including error bodies and HttpClient auto-buffering.</summary>
internal sealed class CliModelResponseHandler : DelegatingHandler
{
    private readonly CliModelResponseLimits _limits;
    internal CliModelResponseHandler(HttpMessageHandler inner, CliModelResponseLimits? limits = null) : base(inner)
    {
        _limits = limits ?? CliModelResponseLimits.Default;
        if (_limits.BodyBytes <= 0 || _limits.LineBytes <= 0 || _limits.Duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(limits));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var deadline = new CancellationTokenSource(_limits.Duration);
        HttpResponseMessage? response = null;
        try
        {
            using var send = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            response = await base.SendAsync(request, send.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > _limits.BodyBytes)
                throw new ModelResponseLimitException("Model response body byte limit exhausted.");
            var streaming = request.Options.TryGetValue(ModelResponsePolicy.StreamingResponse, out var requested) && requested;
            streaming |= string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
            response.Content = new LimitedContent(response.Content, deadline, _limits, streaming);
            return response;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            response?.Dispose(); deadline.Dispose();
            throw new ModelResponseLimitException("Model response duration limit exhausted.");
        }
        catch { response?.Dispose(); deadline.Dispose(); throw; }
    }

    private sealed class LimitedContent : HttpContent
    {
        private readonly HttpContent original;
        private readonly CancellationTokenSource deadline;
        private readonly CliModelResponseLimits limits;
        private readonly bool streaming;
        private readonly object _sync = new();
        private Task<Stream>? _stream;
        private bool _disposed;

        // HttpContent owns its headers; retain content type and declared length without copying the body.
        internal LimitedContent(HttpContent original, CancellationTokenSource deadline, CliModelResponseLimits limits, bool streaming)
        {
            this.original = original; this.deadline = deadline; this.limits = limits; this.streaming = streaming;
            foreach (var header in original.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override bool TryComputeLength(out long length)
        { length = original.Headers.ContentLength ?? 0; return original.Headers.ContentLength.HasValue; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            var source = await CreateContentReadStreamAsync(token).ConfigureAwait(false);
            await source.CopyToAsync(stream, token).ConfigureAwait(false);
        }
        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken token)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _stream ??= OpenAsync(token);
            }
        }
        private async Task<Stream> OpenAsync(CancellationToken token)
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            try { return new LimitedStream(await original.ReadAsStreamAsync(read.Token).ConfigureAwait(false), deadline.Token, limits, streaming); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
            { throw new ModelResponseLimitException("Model response duration limit exhausted."); }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (_sync)
                {
                    if (!_disposed) { _disposed = true; deadline.Cancel(); original.Dispose(); deadline.Dispose(); }
                }
            }
            base.Dispose(disposing);
        }
    }

    private sealed class LimitedStream(Stream source, CancellationToken deadline, CliModelResponseLimits limits, bool streaming) : Stream
    {
        private long _bytes;
        private int _line;
        private ModelResponseLimitException? _failure;
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_failure != null) throw _failure;
            cancellationToken.ThrowIfCancellationRequested();
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline);
            int count;
            try { count = await source.ReadAsync(buffer, read.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            { throw _failure = new ModelResponseLimitException("Model response duration limit exhausted."); }
            _bytes += count;
            if (_bytes > limits.BodyBytes) throw _failure = new ModelResponseLimitException("Model response body byte limit exhausted.");
            if (streaming)
            {
                for (var index = 0; index < count; index++)
                {
                    var value = buffer.Span[index];
                    if (value is 10 or 13) _line = 0;
                    else if (++_line > limits.LineBytes) throw _failure = new ModelResponseLimitException("Model response SSE line byte limit exhausted.");
                }
            }
            return count;
        }
        protected override void Dispose(bool disposing) { if (disposing) source.Dispose(); base.Dispose(disposing); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
