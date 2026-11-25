using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using PersonaBot;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = CompanionDirectoryProtocol.MaxBodyBytes);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("directory", limiter =>
    {
        limiter.PermitLimit = 100;
        limiter.Window = TimeSpan.FromSeconds(1);
        limiter.QueueLimit = 0;
    });
});
var app = builder.Build();
if (builder.Configuration.GetValue<bool>("TrustLoopbackProxy"))
{
    var proxy = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
        ForwardLimit = 1
    };
    proxy.KnownIPNetworks.Clear();
    proxy.KnownProxies.Clear();
    proxy.KnownProxies.Add(IPAddress.Loopback);
    proxy.KnownProxies.Add(IPAddress.IPv6Loopback);
    app.UseForwardedHeaders(proxy);
}
var allowLoopbackHttp = app.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("AllowLoopbackHttp");
app.Use(async (context, next) =>
{
    if (!context.Request.IsHttps && !(allowLoopbackHttp &&
        context.Connection.RemoteIpAddress is { } client && IPAddress.IsLoopback(client)))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    await next(context);
});
app.UseRateLimiter();
var records = new DirectoryRecords(TimeProvider.System);
var endpoints = app.MapGroup("/v1/endpoints").RequireRateLimiting("directory");

endpoints.MapPut("/{id}", async (string id, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (!CompanionDirectoryProtocol.TryKey(id, out var suppliedId) || !TryBearer(context, out var writer) ||
        !CryptographicOperations.FixedTimeEquals(SHA256.HashData(writer), suppliedId)) return Results.NotFound();
    var canonical = Convert.ToHexString(suppliedId);
    CompanionDirectoryUpdate? update;
    try { update = await context.Request.ReadFromJsonAsync<CompanionDirectoryUpdate>(context.RequestAborted); }
    catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return Results.BadRequest(); }
    if (update == null || update.Port is < 0 or > 65535) return Results.BadRequest();
    if (update.Port == 0)
    {
        records.Remove(canonical);
        return Results.NoContent();
    }
    if (!CompanionDirectoryProtocol.TryKey(update.ReadKeyHash, out var reader)) return Results.BadRequest();
    IPAddress? address = context.Connection.RemoteIpAddress;
    if (update.Address != null && !IPAddress.TryParse(update.Address, out address)) return Results.BadRequest();
    if (address == null || !CompanionDirectoryProtocol.IsPublicAddress(address)) return Results.BadRequest();
    if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
    return records.Publish(canonical, reader, address.ToString(), update.Port)
        ? Results.NoContent() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
});

endpoints.MapGet("/{id}", (string id, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (!CompanionDirectoryProtocol.TryKey(id, out var suppliedId) || !TryBearer(context, out var reader)) return Results.NotFound();
    var record = records.Lookup(Convert.ToHexString(suppliedId), SHA256.HashData(reader));
    return record == null ? Results.NotFound() : Results.Ok(record);
});

app.Run();

static bool TryBearer(HttpContext context, out byte[] secret)
{
    secret = [];
    return AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var auth) &&
        string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) &&
        CompanionDirectoryProtocol.TryKey(auth.Parameter, out secret);
}

internal sealed class DirectoryRecords(TimeProvider clock)
{
    private const int RecordLimit = 10_000;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(3);
    private readonly object _gate = new();
    private readonly Dictionary<string, (byte[] Reader, CompanionDirectoryRecord Record)> _records = [];
    private DateTimeOffset _lastSweep;

    public bool Publish(string id, byte[] reader, string address, int port)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (now - _lastSweep >= TimeSpan.FromSeconds(15))
            {
                foreach (var stale in _records.Where(item => item.Value.Record.Expires <= now).Select(item => item.Key).ToArray())
                    _records.Remove(stale);
                _lastSweep = now;
            }
            if (_records.Count >= RecordLimit && !_records.ContainsKey(id)) return false;
            _records[id] = (reader, new(address, port, now + Lifetime));
            return true;
        }
    }

    public CompanionDirectoryRecord? Lookup(string id, byte[] reader)
    {
        lock (_gate)
            return _records.TryGetValue(id, out var value) && value.Record.Expires > clock.GetUtcNow() &&
                CryptographicOperations.FixedTimeEquals(reader, value.Reader) ? value.Record : null;
    }

    public void Remove(string id)
    {
        lock (_gate) _records.Remove(id);
    }
}
