using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace PersonaBot;

internal sealed class CompanionUpnpMapping(IPAddress localAddress, int localPort, int externalPort,
    Func<CancellationToken, Task<CompanionUpnpMapping.Service>>? discover = null, HttpMessageHandler? transport = null) : IDisposable
{
    private const int LeaseSeconds = 180;
    private const string ServicePrefix = "urn:schemas-upnp-org:service:";
    private static readonly string[] Services = ["WANIPConnection:2", "WANIPConnection:1", "WANPPPConnection:1"];
    private static readonly IPEndPoint Multicast = new(IPAddress.Parse("239.255.255.250"), 1900);
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private readonly string _description = "PersonaBot " + Guid.NewGuid().ToString("N")[..12];
    private readonly HttpClient _http = new(transport ?? new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(3),
        MaxResponseContentBufferSize = 128 * 1024
    };
    private Service? _mapping;
    internal sealed record Service(Uri Url, string Type);
    private sealed record Reply(XDocument Document, string? Error);

    public async Task<string> RenewAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var find = discover ?? FindServiceAsync;
        var service = _mapping ?? await find(deadline.Token);
        string external;
        try { external = await ExternalAddressAsync(service, deadline.Token); }
        catch (Exception ex) when (_mapping != null && !deadline.IsCancellationRequested &&
            ex is IOException or HttpRequestException or XmlException)
        {
            service = await find(deadline.Token);
            external = await ExternalAddressAsync(service, deadline.Token);
        }
        var keys = MappingKeys();
        var existing = await ControlAsync(service, "GetSpecificPortMappingEntry", keys, deadline.Token);
        if (!Owned(existing) && existing.Error != "714")
            throw new IOException(Loc.Text("The router did not confirm the port is available. Try a different external port."));
        _mapping = service;
        var add = await ControlAsync(service, "AddPortMapping", [.. keys,
            new("NewInternalPort", localPort.ToString(CultureInfo.InvariantCulture)), new("NewInternalClient", localAddress.ToString()),
            new("NewEnabled", "1"), new("NewPortMappingDescription", _description),
            new("NewLeaseDuration", LeaseSeconds.ToString(CultureInfo.InvariantCulture))], deadline.Token);
        if (add.Error != null) throw new IOException(Loc.Text("The router declined a temporary UPnP mapping."));
        var confirmed = await ControlAsync(service, "GetSpecificPortMappingEntry", keys, deadline.Token);
        if (!Owned(confirmed) || Value(confirmed.Document, "NewEnabled") is not ("1" or "true" or "yes") ||
            !int.TryParse(Value(confirmed.Document, "NewLeaseDuration"), out var duration) ||
            duration is <= 0 or > LeaseSeconds)
        {
            await RemoveAsync(deadline.Token);
            throw new IOException(Loc.Text("The router did not confirm a short-lived mapping."));
        }
        return external;
    }

    public async Task RemoveAsync(CancellationToken token)
    {
        if (_mapping is not { } service) return;
        var keys = MappingKeys();
        var existing = await ControlAsync(service, "GetSpecificPortMappingEntry", keys, token);
        if (Owned(existing))
        {
            var removed = await ControlAsync(service, "DeletePortMapping", keys, token);
            if (removed.Error is not (null or "714")) throw new IOException(Loc.Text("The router declined to remove the temporary mapping."));
        }
        else if (existing.Error is not (null or "714"))
            throw new IOException(Loc.Text("The router did not confirm who owns the temporary mapping."));
        _mapping = null;
    }

    private KeyValuePair<string, string>[] MappingKeys() =>
        [new("NewRemoteHost", ""), new("NewExternalPort", externalPort.ToString(CultureInfo.InvariantCulture)), new("NewProtocol", "TCP")];

    private bool Owned(Reply reply) => reply.Error == null &&
        Value(reply.Document, "NewInternalClient") == localAddress.ToString() &&
        Value(reply.Document, "NewInternalPort") == localPort.ToString(CultureInfo.InvariantCulture) &&
        Value(reply.Document, "NewPortMappingDescription") == _description;

    private async Task<Service> FindServiceAsync(CancellationToken token)
    {
        var gateways = NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
            .Select(adapter => adapter.GetIPProperties())
            .Where(properties => properties.UnicastAddresses.Any(item => item.Address.Equals(localAddress)))
            .SelectMany(properties => properties.GatewayAddresses)
            .Select(item => item.Address)
            .Where(address => ScreenPreviewProtocol.IsLocalAddress(address) && !IPAddress.IsLoopback(address))
            .ToHashSet();
        if (gateways.Count == 0) throw new IOException(Loc.Text("This adapter has no private IPv4 gateway."));
        using var udp = new UdpClient(new IPEndPoint(localAddress, 0));
        udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
        foreach (var target in Services.Select(service => ServicePrefix + service))
        {
            var query = Encoding.ASCII.GetBytes($"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {target}\r\n\r\n");
            await udp.SendAsync(query, Multicast, token);
        }
        using var discovery = CancellationTokenSource.CreateLinkedTokenSource(token);
        discovery.CancelAfter(TimeSpan.FromSeconds(4));
        var tried = new HashSet<Uri>();
        try
        {
            while (tried.Count < 8)
            {
                var packet = await udp.ReceiveAsync(discovery.Token);
                var gateway = packet.RemoteEndPoint.Address;
                if (!gateways.Contains(gateway) || packet.Buffer.Length > 8192) continue;
                var headers = Encoding.ASCII.GetString(packet.Buffer).Split("\r\n");
                var location = headers.FirstOrDefault(header => header.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase))?[9..].Trim();
                if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) || !IsGatewayUrl(uri, gateway) || !tried.Add(uri)) continue;
                try
                {
                    var document = Parse(await _http.GetStringAsync(uri, token));
                    var root = Uri.TryCreate(Value(document, "URLBase"), UriKind.Absolute, out var declared) && IsGatewayUrl(declared, gateway)
                        ? declared : uri;
                    foreach (var item in document.Descendants().Where(element => element.Name.LocalName == "service"))
                    {
                        var type = item.Elements().FirstOrDefault(element => element.Name.LocalName == "serviceType")?.Value;
                        var control = item.Elements().FirstOrDefault(element => element.Name.LocalName == "controlURL")?.Value;
                        if (type == null || !Services.Any(service => type == ServicePrefix + service) ||
                            !Uri.TryCreate(root, control, out var url) || !IsGatewayUrl(url, gateway)) continue;
                        var candidate = new Service(url, type);
                        try { await ExternalAddressAsync(candidate, token); return candidate; }
                        catch (Exception ex) when (ex is HttpRequestException or IOException or XmlException) { }
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or XmlException) { }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        throw new IOException(Loc.Text("No UPnP gateway with a public IPv4 address was found."));
    }

    private async Task<string> ExternalAddressAsync(Service service, CancellationToken token)
    {
        var reply = await ControlAsync(service, "GetExternalIPAddress", [], token);
        if (reply.Error != null || !IPAddress.TryParse(Value(reply.Document, "NewExternalIPAddress"), out var address) ||
            !CompanionDirectoryProtocol.IsPublicAddress(address))
            throw new IOException(Loc.Text("The router did not report a public IPv4 address."));
        return address.ToString();
    }

    private async Task<Reply> ControlAsync(Service service, string action, KeyValuePair<string, string>[] fields, CancellationToken token)
    {
        XNamespace type = service.Type;
        var envelope = new XElement(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "s", Soap),
            new XElement(Soap + "Body", new XElement(type + action, new XAttribute(XNamespace.Xmlns + "u", type),
                fields.Select(field => new XElement(field.Key, field.Value)))));
        using var request = new HttpRequestMessage(HttpMethod.Post, service.Url)
        {
            Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml")
        };
        request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{service.Type}#{action}\"");
        using var response = await _http.SendAsync(request, token);
        var document = Parse(await response.Content.ReadAsStringAsync(token));
        var error = Value(document, "errorCode");
        if (error == null) response.EnsureSuccessStatusCode();
        return new(document, error);
    }

    private static bool IsGatewayUrl(Uri uri, IPAddress gateway) =>
        uri.Scheme == Uri.UriSchemeHttp && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        IPAddress.TryParse(uri.Host, out var address) && address.Equals(gateway);

    private static XDocument Parse(string xml)
    {
        using var text = new StringReader(xml);
        using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 128 * 1024 });
        return XDocument.Load(reader);
    }

    private static string? Value(XDocument document, string name) =>
        document.Descendants().FirstOrDefault(item => item.Name.LocalName == name)?.Value.Trim();

    public void Dispose() => _http.Dispose();
}
