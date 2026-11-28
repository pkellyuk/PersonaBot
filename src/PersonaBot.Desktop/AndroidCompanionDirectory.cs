using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Xml;

namespace PersonaBot;

internal sealed record CompanionRemoteSettings(string Url, int Port, string? PublicAddress = null, bool UseUpnp = false)
{
    public static CompanionRemoteSettings Parse(string? url, decimal? port, string? address, bool useUpnp = false)
    {
        var root = CompanionDirectoryProtocol.Normalize(url) ?? throw new ArgumentException(Loc.Text("Enter an HTTPS directory URL."));
        if (port is not (>= 1 and <= 65535)) throw new ArgumentException(Loc.Text("Enter an external port from 1 to 65535."));
        var external = useUpnp ? null : address?.Trim();
        if (!string.IsNullOrEmpty(external) &&
            (!IPAddress.TryParse(external, out var ip) || !CompanionDirectoryProtocol.IsPublicAddress(ip)))
            throw new ArgumentException(Loc.Text("Enter a public IPv4 address, or let the directory detect it."));
        return new(root.AbsoluteUri, (int)port.Value, string.IsNullOrEmpty(external) ? null : external, useUpnp);
    }
}

// The directory receives only a short-lived address and port for each opted-in PC pairing.
internal sealed class AndroidCompanionDirectory(CompanionRemoteSettings settings, IPEndPoint endpoint) : IDisposable
{
    private readonly CompanionUpnpMapping? _upnp = settings.UseUpnp ? new(endpoint.Address, endpoint.Port, settings.Port) : null;
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(7),
        MaxResponseContentBufferSize = 4096
    };

    public CompanionDirectoryAccess For(AndroidCompanionHost.Phone phone) =>
        new(settings.Url, CompanionDirectoryProtocol.HashKey(phone.PublishKey!), phone.LookupKey!);

    private async Task UpdateAsync(AndroidCompanionHost.Phone phone, int port, string? address, CancellationToken token)
    {
        var root = CompanionDirectoryProtocol.Normalize(settings.Url)!;
        var id = CompanionDirectoryProtocol.HashKey(phone.PublishKey!);
        using var request = new HttpRequestMessage(HttpMethod.Put, CompanionDirectoryProtocol.RecordUri(root, id))
        {
            Content = JsonContent.Create(new CompanionDirectoryUpdate(port,
                CompanionDirectoryProtocol.HashKey(phone.LookupKey!), address))
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phone.PublishKey);
        using var response = await _client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
    }

    public async Task PublishAsync(Func<IReadOnlyList<AndroidCompanionHost.Phone>> phones, Action<string> show,
        SemaphoreSlim changes, CancellationToken token)
    {
        var published = new Dictionary<string, AndroidCompanionHost.Phone>();
        while (!token.IsCancellationRequested)
        {
            try
            {
                var current = phones();
                var currentKeys = current.Select(phone => phone.KeyHash).ToHashSet();
                foreach (var removed in published.Keys.Where(key => !currentKeys.Contains(key)).ToArray())
                {
                    await UpdateAsync(published[removed], 0, null, token);
                    published.Remove(removed);
                }
                var address = settings.PublicAddress;
                if (_upnp != null)
                {
                    try
                    {
                        if (current.Count == 0) await _upnp.RemoveAsync(token);
                        else address = await _upnp.RenewAsync(token);
                    }
                    catch (Exception ex) when (NetworkFailure(ex))
                    {
                        if (token.IsCancellationRequested) return;
                        var reason = ex is IOException ? ex.Message : Loc.Text("The router did not respond to UPnP.");
                        show(Loc.Format("{0} You can switch to manual forwarding.", reason));
                        await changes.WaitAsync(TimeSpan.FromSeconds(45), token);
                        continue;
                    }
                }
                foreach (var phone in current)
                {
                    await UpdateAsync(phone, settings.Port, address, token);
                    published[phone.KeyHash] = phone;
                }
                show(current.Count == 0 ? Loc.Text("Pair a phone to publish a remote address.")
                    : _upnp != null ? Loc.Text("UPnP port mapped and remote address published. Try connecting from mobile data.")
                    : Loc.Text("Remote address published. Try connecting from mobile data."));
            }
            catch (Exception ex) when (NetworkFailure(ex))
            {
                if (token.IsCancellationRequested) return;
                Trace.WriteLine($"Companion directory publication failed ({ex.GetType().Name}).");
                show(Loc.Text("Directory update failed. Check the HTTPS URL and public IPv4 address."));
            }
            try { await changes.WaitAsync(TimeSpan.FromSeconds(45), token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        }
    }

    public async Task WithdrawAsync(IReadOnlyList<AndroidCompanionHost.Phone> phones)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var directory = Task.WhenAll(phones.Select(phone => UpdateAsync(phone, 0, null, deadline.Token)));
        try { await Task.WhenAll(directory, _upnp?.RemoveAsync(deadline.Token) ?? Task.CompletedTask); }
        catch (Exception ex) when (NetworkFailure(ex))
        {
            Trace.WriteLine("Some companion directory records or the UPnP mapping will expire on their own.");
        }
    }

    private static bool NetworkFailure(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException or
            SocketException or NetworkInformationException or XmlException;

    public void Dispose()
    {
        _client.Dispose();
        _upnp?.Dispose();
    }
}
