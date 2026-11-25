using System.Net;
using System.Net.Http;
using System.Xml.Linq;
using PersonaBot;
using Xunit;

public sealed class CompanionUpnpTests
{
    [Fact]
    public async Task RenewsOnlyTheTemporaryMappingItCreated()
    {
        var router = new Router();
        using var mapping = Create(router);

        Assert.Equal("1.1.1.1", await mapping.RenewAsync(CancellationToken.None));
        router.PublicAddress = "8.8.8.8";
        Assert.Equal("8.8.8.8", await mapping.RenewAsync(CancellationToken.None));
        Assert.Equal(2, router.Added);
        Assert.Equal("180", router.Entry!["NewLeaseDuration"]);
        Assert.Equal("192.168.2.5", router.Entry["NewInternalClient"]);
        Assert.Equal("38145", router.Entry["NewInternalPort"]);
        await mapping.RemoveAsync(CancellationToken.None);
        Assert.Null(router.Entry);
        Assert.Equal(1, router.Removed);
    }

    [Fact]
    public async Task RejectsAnOccupiedPortEvenIfItPointsToTheSamePc()
    {
        var router = new Router
        {
            Entry = new()
            {
                ["NewInternalClient"] = "192.168.2.5",
                ["NewInternalPort"] = "38145",
                ["NewPortMappingDescription"] = "Existing application"
            }
        };
        using var mapping = Create(router);

        await Assert.ThrowsAsync<IOException>(() => mapping.RenewAsync(CancellationToken.None));
        await mapping.RemoveAsync(CancellationToken.None);
        Assert.Equal(0, router.Added);
        Assert.Equal(0, router.Removed);
    }

    [Fact]
    public async Task RejectsAndRemovesAMappingWhenTheRouterIgnoresTheLease()
    {
        var router = new Router { Permanent = true };
        using var mapping = Create(router);

        await Assert.ThrowsAsync<IOException>(() => mapping.RenewAsync(CancellationToken.None));
        Assert.Equal(1, router.Added);
        Assert.Equal(1, router.Removed);
        Assert.Null(router.Entry);
    }

    private static CompanionUpnpMapping Create(Router router) =>
        new(IPAddress.Parse("192.168.2.5"), 38145, 38146,
            _ => Task.FromResult(new CompanionUpnpMapping.Service(new Uri("http://192.168.2.1/wan"), Router.ServiceType)), router);

    private sealed class Router : HttpMessageHandler
    {
        public const string ServiceType = "urn:schemas-upnp-org:service:WANIPConnection:2";
        private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
        public Dictionary<string, string>? Entry { get; set; }
        public string PublicAddress { get; set; } = "1.1.1.1";
        public bool Permanent { get; init; }
        public int Added { get; private set; }
        public int Removed { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(new Uri("http://192.168.2.1/wan"), request.RequestUri);
            var xml = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var body = Assert.Single(xml.Root!.Element(Soap + "Body")!.Elements());
            var action = body.Name.LocalName;
            Assert.Equal($"\"{ServiceType}#{action}\"", Assert.Single(request.Headers.GetValues("SOAPAction")));
            var fields = body.Elements().ToDictionary(element => element.Name.LocalName, element => element.Value);
            if (action == "GetExternalIPAddress")
                return Respond(action, [new("NewExternalIPAddress", PublicAddress)]);
            Assert.Equal("38146", fields["NewExternalPort"]);
            Assert.Equal("TCP", fields["NewProtocol"]);
            Assert.Equal("", fields["NewRemoteHost"]);
            switch (action)
            {
                case "GetSpecificPortMappingEntry":
                    return Entry == null ? Respond(action, [], error: "714") : Respond(action, Entry);
                case "AddPortMapping":
                    Added++;
                    Entry = fields;
                    if (Permanent) Entry["NewLeaseDuration"] = "0";
                    return Respond(action, []);
                case "DeletePortMapping":
                    Removed++;
                    Entry = null;
                    return Respond(action, []);
                default:
                    throw new InvalidOperationException(action);
            }
        }

        private static HttpResponseMessage Respond(string action, IEnumerable<KeyValuePair<string, string>> fields, string? error = null)
        {
            var body = error == null
                ? new XElement(XName.Get(action + "Response", ServiceType), fields.Select(pair => new XElement(pair.Key, pair.Value)))
                : new XElement(Soap + "Fault", new XElement("detail", new XElement("UPnPError", new XElement("errorCode", error))));
            return new(error == null ? HttpStatusCode.OK : HttpStatusCode.InternalServerError)
            {
                Content = new StringContent(new XElement(Soap + "Envelope", new XElement(Soap + "Body", body)).ToString())
            };
        }
    }
}
