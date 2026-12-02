using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;

namespace PersonaBot;

internal sealed class CompanionConnectionException(string message, Exception? inner = null) : IOException(message, inner);

internal interface ICompanionClient
{
    string Address { get; }
    bool DirectRemote { get; }
    bool HasDirectory { get; }
    void SetDirectory(CompanionDirectoryAccess? value);
    Task<CompanionReply> RequestAsync(CompanionRequest request, CancellationToken token);
    IAsyncEnumerable<byte[]> FramesAsync(CompanionRequest request, CancellationToken token,
        Action<CompanionScreenIdentity?>? screenIdentity = null);
    Task ControlAsync(CompanionRequest request, ChannelReader<CompanionInput> commands, Action acquired, CancellationToken token);
}

internal sealed class CompanionClient(string code, CompanionDirectoryAccess? directory = null,
    HttpClient? directoryTransport = null, Func<TcpClient, IPEndPoint, CancellationToken, Task>? dial = null) : ICompanionClient
{
    private static readonly HttpClient DirectoryClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 4096
    };
    private readonly (IPAddress Address, int Port, byte[] Fingerprint, byte[] Token) _endpoint =
        ScreenPreviewProtocol.ParseCode(code);
    private volatile CompanionDirectoryAccess? _directory = directory;
    private volatile RemoteRoute? _route;
    private sealed record RemoteRoute(IPAddress Address, int Port, DateTimeOffset RetryLocalAt);
    private sealed record Session(TcpClient Client, SslStream Stream) : IDisposable
    {
        public void Dispose()
        {
            Stream.Dispose();
            Client.Dispose();
        }
    }

    public string Address => $"{_endpoint.Address}:{_endpoint.Port}";
    public bool DirectRemote { get; private set; }
    public bool HasDirectory => _directory != null;

    public void SetDirectory(CompanionDirectoryAccess? value)
    {
        if (_directory == value) return;
        _route = null;
        _directory = value;
    }

    public async Task<CompanionReply> RequestAsync(CompanionRequest request, CancellationToken token)
    {
        using var session = await OpenAsync(token);
        return await SendAsync(session.Stream, request, token);
    }

    public async IAsyncEnumerable<byte[]> FramesAsync(CompanionRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token,
        Action<CompanionScreenIdentity?>? screenIdentity = null)
    {
        using var session = await OpenAsync(token);
        var response = await SendAsync(session.Stream, request, token);
        if (response.Error is { } error) throw new InvalidOperationException(error);
        screenIdentity?.Invoke(response.ScreenIdentity);
        while (!token.IsCancellationRequested)
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
            read.CancelAfter(TimeSpan.FromSeconds(10));
            var frame = await ScreenPreviewProtocol.ReceiveFrameAsync(session.Stream, read.Token);
            if (frame.Length != 0) yield return frame;
        }
    }

    public async Task ControlAsync(CompanionRequest request, ChannelReader<CompanionInput> commands, Action acquired,
        CancellationToken token)
    {
        using var session = await OpenAsync(token);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(20));
        var response = await SendAsync(session.Stream, request, startup.Token);
        if (response.Error is { } error) throw new CompanionConnectionException(error);
        acquired();
        var closed = session.Stream.ReadAsync(new byte[1].AsMemory(), lifetime.Token).AsTask();
        var sent = SendInputsAsync();
        var completed = await Task.WhenAny(sent, closed);
        await lifetime.CancelAsync();
        try
        {
            await completed;
            token.ThrowIfCancellationRequested();
            throw new CompanionConnectionException(Loc.Text("The PC released screen control."));
        }
        finally
        {
            try { await Task.WhenAll(sent, closed); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
        }

        async Task SendInputsAsync()
        {
            while (!lifetime.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(2));
                CompanionInput input;
                try { input = await commands.ReadAsync(heartbeat.Token); }
                catch (OperationCanceledException) when (!lifetime.IsCancellationRequested) { input = new("keep-alive"); }
                using var write = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                write.CancelAfter(TimeSpan.FromSeconds(6));
                await AndroidCompanionProtocol.WriteAsync(session.Stream, input, 8_192, write.Token);
            }
        }
    }

    private async Task<Session> OpenAsync(CancellationToken token)
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(10));
        var directory = _directory;
        if (directory == null)
        {
            return await ConnectAsync(_endpoint.Address, _endpoint.Port, remote: false, handshake.Token);
        }

        if (_route is { } route && route.RetryLocalAt > DateTimeOffset.UtcNow)
        {
            using var cachedDeadline = CancellationTokenSource.CreateLinkedTokenSource(handshake.Token);
            cachedDeadline.CancelAfter(TimeSpan.FromSeconds(3));
            try { return await ConnectAsync(route.Address, route.Port, remote: true, cachedDeadline.Token); }
            catch (Exception ex) when (CanRetry(ex, token))
            {
                _route = null;
            }
        }

        using var localDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        localDeadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var session = await ConnectAsync(_endpoint.Address, _endpoint.Port, remote: false, localDeadline.Token);
            _route = null;
            return session;
        }
        catch (Exception ex) when (CanRetry(ex, token))
        {
            if (CompanionDirectoryProtocol.Normalize(directory.Url) is not { } root ||
                !CompanionDirectoryProtocol.TryKey(directory.Id, out _) ||
                !CompanionDirectoryProtocol.TryKey(directory.ReadKey, out _)) throw;
            using var lookup = new HttpRequestMessage(HttpMethod.Get, CompanionDirectoryProtocol.RecordUri(root, directory.Id));
            lookup.Headers.Authorization = new AuthenticationHeaderValue("Bearer", directory.ReadKey);
            CompanionDirectoryRecord? record;
            try
            {
                using var response = await (directoryTransport ?? DirectoryClient).SendAsync(lookup, handshake.Token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new CompanionConnectionException(Loc.Text("No current remote address. Check that the PC is running and remote access is enabled."));
                response.EnsureSuccessStatusCode();
                record = await response.Content.ReadFromJsonAsync<CompanionDirectoryRecord>(cancellationToken: handshake.Token);
            }
            catch (Exception lookupError) when (!token.IsCancellationRequested &&
                lookupError is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
            {
                throw new CompanionConnectionException(Loc.Text("Could not look up the PC’s remote address."), lookupError);
            }
            if (record == null || !IPAddress.TryParse(record.Address, out var address) ||
                !CompanionDirectoryProtocol.IsPublicAddress(address) || record.Port is < 1 or > 65535 ||
                record.Expires <= DateTimeOffset.UtcNow)
                throw new CompanionConnectionException(Loc.Text("The PC’s remote address is invalid or has expired."));
            var retryLocal = DateTimeOffset.UtcNow.AddSeconds(30);
            var found = new RemoteRoute(address, record.Port, record.Expires < retryLocal ? record.Expires : retryLocal);
            Session session;
            try { session = await ConnectAsync(found.Address, found.Port, remote: true, handshake.Token); }
            catch (Exception connectionError) when (CanRetry(connectionError, token) &&
                connectionError is not (AuthenticationException or EndOfStreamException))
            {
                throw new CompanionConnectionException(Loc.Text("The PC’s remote address is listed but unreachable."), connectionError);
            }
            if (_directory == directory) _route = found;
            return session;
        }
    }

    private async Task<Session> ConnectAsync(IPAddress address, int port, bool remote, CancellationToken token)
    {
        var client = new TcpClient();
        try
        {
            var secure = await ScreenPreviewProtocol.ConnectAsync(client, (address, port, _endpoint.Fingerprint, _endpoint.Token), token, dial);
            DirectRemote = remote;
            return new(client, secure);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static bool CanRetry(Exception ex, CancellationToken token) =>
        !token.IsCancellationRequested && ex is IOException or SocketException or OperationCanceledException or AuthenticationException;

    private static async Task<CompanionReply> SendAsync(Stream secure, CompanionRequest request, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(request.Action == "pair" ? 105 : 24));
        await AndroidCompanionProtocol.WriteAsync(secure, request, request.Upload == null && request.RecordingEdit == null
            ? AndroidCompanionProtocol.MaxRequestBytes : AndroidCompanionProtocol.MaxUploadRequestBytes, deadline.Token);
        return await AndroidCompanionProtocol.ReadAsync<CompanionReply>(secure, AndroidCompanionProtocol.MaxReplyBytes, deadline.Token);
    }
}
