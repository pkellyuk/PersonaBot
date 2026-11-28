using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace PersonaBot;

internal sealed partial class AndroidCompanionHost : IAsyncDisposable
{
    internal sealed record Phone(string Name, string KeyHash, string? PublishKey = null, string? LookupKey = null);
    internal sealed record Response(CompanionReply Reply, IGuestScreen? Screen = null, CompanionControl? Control = null,
        Func<CompanionPointer?>? Pointer = null);

    private sealed record PairedPhone(Phone Phone, CancellationTokenSource Revocation);
    private sealed record Remote(AndroidCompanionDirectory Directory, CancellationTokenSource Stop, SemaphoreSlim Pulse,
        Action Changed, Task Publication);
    private readonly object _gate = new();
    private readonly Dictionary<string, PairedPhone> _phones;
    private readonly List<CancellationTokenSource> _revoked = [];
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate;
    private readonly CancellationTokenSource _end = new();
    private readonly Task _server;
    private readonly string _statePath;
    private readonly IKeyStore _protection;
    private readonly IPAddress _address;
    private readonly byte[]? _netmask;
    private readonly HashSet<IPAddress> _gateways;
    private volatile Remote? _remote;
    private (string Hash, DateTimeOffset Expires)? _offer;

    public AndroidCompanionHost(IPAddress address, int port, string folder, IKeyStore protection,
        Func<string, CancellationToken, Task<bool>> approve,
        Func<CompanionRequest, CancellationToken, Task<Response>> handle)
    {
        if (!ScreenPreviewProtocol.IsLocalAddress(address)) throw new ArgumentException(Loc.Text("Choose a private IPv4 address."));
        _address = address;
        var adapter = NetworkInterface.GetAllNetworkInterfaces().Select(item => item.GetIPProperties())
            .FirstOrDefault(properties => properties.UnicastAddresses.Any(item => item.Address.Equals(address)));
        _netmask = adapter?.UnicastAddresses.First(item => item.Address.Equals(address)).IPv4Mask?.GetAddressBytes();
        _gateways = adapter?.GatewayAddresses.Select(item => item.Address).ToHashSet() ?? [];
        _protection = protection;
        Directory.CreateDirectory(folder);
        _statePath = Path.Combine(folder, "phones.dat");
        var savedPhones = ReadPhones();
        var phones = savedPhones.Select(WithDirectoryKeys).ToArray();
        if (!savedPhones.SequenceEqual(phones)) SavePhones(phones);
        _phones = phones.ToDictionary(phone => phone.KeyHash, phone => new PairedPhone(phone, new()));
        _certificate = LoadCertificate(Path.Combine(folder, "identity.dat"));
        _listener = new TcpListener(address, port);
        try { _listener.Start(12); }
        catch
        {
            foreach (var phone in _phones.Values) phone.Revocation.Dispose();
            _certificate.Dispose();
            _end.Dispose();
            throw;
        }
        _server = Task.Run(() => ListenAsync(approve, handle));
    }

    public string Endpoint => _listener.LocalEndpoint.ToString()!;
    public event Action? PhonesChanged;

    public void StartRemote(CompanionRemoteSettings settings, Action<string> show)
    {
        if (_remote != null) throw new InvalidOperationException(Loc.Text("Remote access is already enabled."));
        if (IPAddress.IsLoopback(_address)) throw new ArgumentException(Loc.Text("Choose the PC’s private network address to enable remote access."));
        var directory = new AndroidCompanionDirectory(settings, (IPEndPoint)_listener.LocalEndpoint);
        var stop = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
        var pulse = new SemaphoreSlim(0, 1);
        void Changed()
        {
            try { pulse.Release(); }
            catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException) { }
        }
        PhonesChanged += Changed;
        _remote = new(directory, stop, pulse, Changed, Task.Run(() => directory.PublishAsync(Phones, show, pulse, stop.Token)));
    }

    public async Task StopRemoteAsync()
    {
        var remote = _remote;
        _remote = null;
        if (remote == null) return;
        PhonesChanged -= remote.Changed;
        await remote.Stop.CancelAsync();
        try
        {
            await remote.Publication;
            await remote.Directory.WithdrawAsync(Phones());
        }
        finally
        {
            remote.Directory.Dispose();
            remote.Pulse.Dispose();
            // An accepted socket may still be completing its handshake.
            lock (_gate) _revoked.Add(remote.Stop);
        }
    }

    public IReadOnlyList<Phone> Phones()
    {
        lock (_gate) return _phones.Values.Select(entry => entry.Phone).ToArray();
    }

    public string Offer()
    {
        var secret = RandomNumberGenerator.GetBytes(ScreenPreviewProtocol.TokenSize);
        lock (_gate) _offer = (Hash(secret), DateTimeOffset.UtcNow.AddMinutes(2));
        return Code(secret);
    }

    public void Revoke(string keyHash)
    {
        lock (_gate)
        {
            if (!_phones.TryGetValue(keyHash, out var phone)) return;
            SavePhones(_phones.Values.Where(entry => entry != phone).Select(entry => entry.Phone));
            _phones.Remove(keyHash);
            phone.Revocation.Cancel();
            _revoked.Add(phone.Revocation);
        }
        PhonesChanged?.Invoke();
    }

    private string Code(ReadOnlySpan<byte> secret) =>
        $"{Endpoint}/{_certificate.GetCertHashString(HashAlgorithmName.SHA256)}{Convert.ToHexString(secret)}";

    private static string Hash(ReadOnlySpan<byte> secret) => Convert.ToHexString(SHA256.HashData(secret));

    private static Phone WithDirectoryKeys(Phone phone) =>
        phone.PublishKey != null && phone.LookupKey != null ? phone : phone with
        {
            PublishKey = CompanionDirectoryProtocol.NewKey(), LookupKey = CompanionDirectoryProtocol.NewKey()
        };

    private bool IsLocalPeer(IPAddress peer)
    {
        if (IPAddress.IsLoopback(_address)) return IPAddress.IsLoopback(peer);
        if (_netmask == null || peer.AddressFamily != AddressFamily.InterNetwork || _gateways.Contains(peer)) return false;
        var local = _address.GetAddressBytes();
        var other = peer.GetAddressBytes();
        for (var i = 0; i < local.Length; i++)
            if ((local[i] & _netmask[i]) != (other[i] & _netmask[i])) return false;
        return true;
    }

    private X509Certificate2 LoadCertificate(string path)
    {
        if (File.Exists(path))
            return X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(_protection.Unprotect(File.ReadAllText(path))),
                null, X509KeyStorageFlags.UserKeySet);
        var certificate = AndroidScreenPreview.CreateCertificate("PersonaBot Android Companion", TimeSpan.FromDays(3650));
        try
        {
            SaveProtected(path, Convert.ToBase64String(certificate.Export(X509ContentType.Pkcs12)));
            return certificate;
        }
        catch { certificate.Dispose(); throw; }
    }

    private Phone[] ReadPhones() => File.Exists(_statePath)
        ? JsonSerializer.Deserialize<Phone[]>(_protection.Unprotect(File.ReadAllText(_statePath))) ?? [] : [];

    private void SavePhones(IEnumerable<Phone> phones) => SaveProtected(_statePath, JsonSerializer.Serialize(phones));

    private void SaveProtected(string path, string value)
    {
        File.WriteAllText(path + ".tmp", _protection.Protect(value));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private async Task ListenAsync(Func<string, CancellationToken, Task<bool>> approve,
        Func<CompanionRequest, CancellationToken, Task<Response>> handle)
    {
        var clients = new List<Task>();
        var remoteClients = new List<Task>();
        try
        {
            while (!_end.IsCancellationRequested)
            {
                clients.RemoveAll(task => task.IsCompleted);
                if (clients.Count >= 12) await Task.WhenAny(clients).WaitAsync(_end.Token);
                else
                {
                    var client = await _listener.AcceptTcpClientAsync(_end.Token);
                    var local = client.Client.RemoteEndPoint is IPEndPoint peer && IsLocalPeer(peer.Address);
                    var remote = local ? null : _remote;
                    if (remote != null) remoteClients.RemoveAll(task => task.IsCompleted);
                    if (!local && (remote == null || remoteClients.Count >= 4))
                    {
                        client.Dispose();
                        continue;
                    }
                    var session = ServeAsync(client, remote, approve, handle);
                    clients.Add(session);
                    if (remote != null) remoteClients.Add(session);
                }
            }
        }
        catch (OperationCanceledException) when (_end.IsCancellationRequested) { }
        finally { await Task.WhenAll(clients); }
    }

    private async Task ServeAsync(TcpClient client, Remote? remote, Func<string, CancellationToken, Task<bool>> approve,
        Func<CompanionRequest, CancellationToken, Task<Response>> handle)
    {
        using (client)
        using (var stream = new SslStream(client.GetStream()))
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(_end.Token, remote?.Stop.Token ?? CancellationToken.None))
        {
            try
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(8));
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, handshake.Token);
                var token = new byte[ScreenPreviewProtocol.TokenSize];
                await stream.ReadExactlyAsync(token, handshake.Token);
                var hash = Hash(token);
                CryptographicOperations.ZeroMemory(token);
                PairedPhone? paired;
                lock (_gate)
                {
                    _phones.TryGetValue(hash, out paired);
                    if (paired == null && (remote != null || !IsOffer(hash))) return;
                }
                await ScreenPreviewProtocol.WriteFrameAsync(stream, [], handshake.Token);
                var request = await AndroidCompanionProtocol.ReadAsync<CompanionRequest>(
                    stream, paired == null ? AndroidCompanionProtocol.MaxRequestBytes : AndroidCompanionProtocol.MaxUploadRequestBytes,
                    handshake.Token);
                using var session = CancellationTokenSource.CreateLinkedTokenSource(
                    _end.Token, paired?.Revocation.Token ?? CancellationToken.None, remote?.Stop.Token ?? CancellationToken.None);
                session.CancelAfter(TimeSpan.FromSeconds(paired == null ? 100 : 20));
                Response response;
                try
                {
                    response = paired == null
                        ? new(await PairAsync(hash, request, approve, session.Token))
                        : await handle(request, session.Token);
                }
                catch (InvalidOperationException ex) { response = new(new(Error: ex.Message)); }
                if (request.Action == "overview" && paired != null && response.Reply.Error == null)
                    response = response with { Reply = response.Reply with { Directory = _remote?.Directory.For(paired.Phone) } };
                if (response.Control is { } control)
                {
                    await DriveScreenAsync(stream, control, session);
                    return;
                }
                session.Token.ThrowIfCancellationRequested();
                await AndroidCompanionProtocol.WriteAsync(stream, response.Reply, AndroidCompanionProtocol.MaxReplyBytes, session.Token);
                if (response is { Screen: { } screen, Reply.Error: null })
                {
                    session.CancelAfter(Timeout.InfiniteTimeSpan);
                    await AndroidScreenPreview.SendAsync(stream, ct => response.Pointer is { } pointer
                        ? ScreenFramesWithPointer(screen, pointer, ct) : ScreenFrames(screen, ct), session.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or AuthenticationException or
                OperationCanceledException or JsonException or CryptographicException or InvalidOperationException)
            {
                Trace.WriteLine($"Android companion connection ended ({ex.GetType().Name}).");
            }
        }
    }

    private bool IsOffer(string hash) => _offer is { } offer && offer.Hash == hash && offer.Expires > DateTimeOffset.UtcNow;

    private async Task<CompanionReply> PairAsync(string hash, CompanionRequest request,
        Func<string, CancellationToken, Task<bool>> approve, CancellationToken token)
    {
        if (request.Action != "pair" || request.DeviceName is not { Length: > 0 and <= 60 } name)
            return new(Error: Loc.Text("Use this code to pair a phone first."));
        name = string.Concat(name.Where(ch => !char.IsControl(ch))).Trim();
        if (name.Length == 0) return new(Error: Loc.Text("Enter a phone name."));
        lock (_gate)
        {
            if (!IsOffer(hash)) return new(Error: Loc.Text("This pairing code has expired."));
            _offer = null;
        }
        if (!await approve(name, token)) return new(Error: Loc.Text("The PC did not approve this phone."));
        token.ThrowIfCancellationRequested();
        var secret = RandomNumberGenerator.GetBytes(ScreenPreviewProtocol.TokenSize);
        var phone = WithDirectoryKeys(new Phone(name, Hash(secret)));
        lock (_gate)
        {
            SavePhones(_phones.Values.Select(entry => entry.Phone).Append(phone));
            _phones.Add(phone.KeyHash, new(phone, new()));
        }
        PhonesChanged?.Invoke();
        return new(Pc: Environment.MachineName, DeviceCode: Code(secret), Directory: _remote?.Directory.For(phone));
    }

    private static async IAsyncEnumerable<byte[]> ScreenFrames(IGuestScreen screen,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        if (screen is IGuestDisplayStream display)
        {
            await foreach (var frame in AndroidScreenPreview.EncodeAsync(display, token)) yield return frame;
            yield break;
        }
        while (!token.IsCancellationRequested)
        {
            using var bitmap = SkiaSharp.SKBitmap.Decode(await screen.CaptureAsync(token));
            if (bitmap == null) throw new IOException("The VM returned an invalid screen capture.");
            using var jpeg = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 70);
            yield return jpeg.ToArray();
            await Task.Delay(350, token);
        }
    }

    private static async IAsyncEnumerable<byte[]> ScreenFramesWithPointer(IGuestScreen screen, Func<CompanionPointer?> pointer,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var frames = ScreenFrames(screen, stop.Token).GetAsyncEnumerator();
        Task<bool>? pending = null;
        CompanionPointer? sent = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                pending ??= frames.MoveNextAsync().AsTask();
                try { await pending.WaitAsync(TimeSpan.FromMilliseconds(65), token); }
                catch (TimeoutException) { }
                if (pointer() is { } current && current != sent)
                {
                    sent = current;
                    yield return current.Encode();
                }
                if (!pending.IsCompleted) continue;
                if (!await pending) yield break;
                pending = null;
                yield return frames.Current;
            }
        }
        finally
        {
            await stop.CancelAsync();
            if (pending != null)
                try { await pending; } catch (OperationCanceledException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _end.CancelAsync();
        try
        {
            await StopRemoteAsync();
            await _server;
        }
        finally
        {
            _listener.Stop();
            _certificate.Dispose();
            foreach (var phone in _phones.Values) phone.Revocation.Dispose();
            foreach (var revoked in _revoked) revoked.Dispose();
            _end.Dispose();
        }
    }
}
