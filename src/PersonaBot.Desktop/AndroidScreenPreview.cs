using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PersonaBot;

internal sealed class AndroidScreenPreview : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly byte[] _token = RandomNumberGenerator.GetBytes(ScreenPreviewProtocol.TokenSize);
    private readonly X509Certificate2 _certificate;
    private readonly Task _server;

    public AndroidScreenPreview(IPAddress address, Func<CancellationToken, IAsyncEnumerable<byte[]>> frames)
    {
        if (!ScreenPreviewProtocol.IsLocalAddress(address)) throw new ArgumentException(Loc.Text("Use the PC's private IPv4 address."));
        _certificate = CreateCertificate("PersonaBot Screen Preview", TimeSpan.FromDays(1));
        _listener = new TcpListener(address, 0);
        try { _listener.Start(1); }
        catch
        {
            _certificate.Dispose();
            _stop.Dispose();
            throw;
        }
        Code = $"{_listener.LocalEndpoint}/{Convert.ToHexString(_certificate.GetCertHash(HashAlgorithmName.SHA256))}{Convert.ToHexString(_token)}";
        _server = Task.Run(() => ServeAsync(frames, _stop.Token));
    }

    public string Code { get; }

    private async Task ServeAsync(Func<CancellationToken, IAsyncEnumerable<byte[]>> frames, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(token);
                using var secure = new SslStream(client.GetStream());
                using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    handshake.CancelAfter(TimeSpan.FromSeconds(5));
                    await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                    }, handshake.Token);
                    var supplied = new byte[_token.Length];
                    await secure.ReadExactlyAsync(supplied, handshake.Token);
                    if (!CryptographicOperations.FixedTimeEquals(supplied, _token)) continue;
                    await ScreenPreviewProtocol.WriteFrameAsync(secure, [], handshake.Token);
                }
                await SendAsync(secure, frames, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException or InvalidOperationException)
            {
                Trace.WriteLine($"Android screen preview client disconnected ({ex.GetType().Name}).");
            }
        }
    }

    internal static X509Certificate2 CreateCertificate(string name, TimeSpan lifetime)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.Add(lifetime));
        // Windows Schannel needs a certificate backed by an OS key container.
        return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
    }

    internal static async Task SendAsync(Stream stream, Func<CancellationToken, IAsyncEnumerable<byte[]>> frames, CancellationToken token)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var current = frames(connection.Token).GetAsyncEnumerator(connection.Token);
        Task<bool>? next = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                next ??= current.MoveNextAsync().AsTask();
                byte[] frame = [];
                try
                {
                    if (!await next.WaitAsync(TimeSpan.FromSeconds(3), token)) break;
                    frame = current.Current;
                    next = null;
                }
                catch (TimeoutException) { } // Keep idle sessions observable across a Wi-Fi interruption.
                using var write = CancellationTokenSource.CreateLinkedTokenSource(token);
                write.CancelAfter(TimeSpan.FromSeconds(5));
                await ScreenPreviewProtocol.WriteFrameAsync(stream, frame, write.Token);
                await ScreenPreviewProtocol.RequireFrameAcknowledgmentAsync(stream, write.Token);
                if (frame.Length != 0 && !CompanionPointer.IsPacket(frame)) await Task.Delay(125, token);
            }
        }
        finally
        {
            await connection.CancelAsync();
            // Finish the pending read before disposing the underlying async iterator.
            if (next != null)
                try { await next; } catch (OperationCanceledException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await _server; }
        finally
        {
            _listener.Stop();
            _certificate.Dispose();
            _stop.Dispose();
        }
    }

    public static void Show(Window owner, IPAddress address, Func<IGuestDisplayStream?> display)
    {
        AndroidScreenPreview? server = null;
        var status = new TextBlock { Text = Loc.Text("Select a running VM, then start its read-only main display preview."), TextWrapping = TextWrapping.Wrap };
        var code = new TextBox { IsReadOnly = true, IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var start = new Button { Content = Loc.Text("Start screen preview") };
        var window = new Window
        {
            Title = Loc.Text("Android screen preview"), Width = 490, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(18), Spacing = 10, Children = { status, code, start } }
        };
        start.Click += (_, _) =>
        {
            var source = display();
            if (source == null) { status.Text = Loc.Text("Start an Ubuntu or Debian VM first."); return; }
            try
            {
                server = new AndroidScreenPreview(address, token => EncodeAsync(source, token));
                code.Text = server.Code;
                code.IsVisible = true;
                status.Text = Loc.Text("Enter this code in the PersonaBot Screen Preview Android app. Close this window to stop sharing.");
                start.IsVisible = false;
            }
            catch (SocketException)
            {
                status.Text = Loc.Text("Could not listen on that IP address. Check it belongs to this PC’s Wi-Fi adapter.");
            }
        };
        window.Closed += async (_, _) => { if (server != null) await server.DisposeAsync(); };
        window.Show(owner);
    }

    internal static async IAsyncEnumerable<byte[]> EncodeAsync(IGuestDisplayStream source,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var frame in source.StreamDisplayAsync(token))
            yield return DesktopSurface.EncodeFrameJpeg((frame.Pixels.ToArray(), frame.Width, frame.Height, false), quality: 70);
    }
}
