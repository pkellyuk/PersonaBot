using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Services;

namespace Automaton.Mcp.Transport;

/// <summary>
/// MCP Streamable HTTP transport (spec revision 2025-03-26+). Every JSON-RPC message is
/// POSTed to the endpoint; responses arrive either as a plain JSON body or as an SSE
/// stream on the POST response. The Mcp-Session-Id header is captured from the
/// initialize response and echoed on subsequent requests.
/// </summary>
public sealed class HttpTransport : IMcpTransport
{
    private readonly Uri _endpoint;
    private readonly IReadOnlyDictionary<string, string> _headers;
    private readonly string _logName;
    private readonly HttpClient _httpClient;

    private string? _sessionId;
    private bool _closedRaised;
    private bool _disposed;

    public event Action<JsonObject>? MessageReceived;
    public event Action<string>? Closed;

    public HttpTransport(string url, IReadOnlyDictionary<string, string> headers, string logName)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("URL must not be empty.", nameof(url));
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) ||
            (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"'{url}' is not a valid http(s) URL.", nameof(url));
        }

        _endpoint = endpoint;
        _headers = headers ?? new Dictionary<string, string>();
        _logName = string.IsNullOrWhiteSpace(logName) ? endpoint.Host : logName;
        _httpClient = new HttpClient
        {
            // Individual requests are governed by the caller's CancellationToken; this is a backstop.
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[MCP][HttpTransport.StartAsync] Transport ready for '{_logName}' -> {_endpoint}");
        // Nothing to do up front: the connection is established by the first POST (initialize).
        return Task.CompletedTask;
    }

    public async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
    {
        if (message == null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(HttpTransport));
        }

        var json = message.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        if (!string.IsNullOrEmpty(_sessionId))
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
        }

        foreach (var header in _headers)
        {
            if (string.IsNullOrWhiteSpace(header.Key))
            {
                continue;
            }

            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            RaiseClosed($"HTTP request to '{_logName}' failed: {ex.Message}");
            throw new InvalidOperationException($"MCP server '{_logName}' is unreachable: {ex.Message}", ex);
        }

        using (response)
        {
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
            {
                var newSessionId = sessionValues.FirstOrDefault();
                if (!string.IsNullOrEmpty(newSessionId) && newSessionId != _sessionId)
                {
                    _sessionId = newSessionId;
                    AutomatonDebug.Log($"[MCP][HttpTransport.SendAsync] '{_logName}' assigned session id");
                }
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await SafeReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"MCP server '{_logName}' returned HTTP {(int)response.StatusCode}: {Truncate(body, 500)}");
            }

            var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (contentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await ReadSseStreamAsync(response, cancellationToken).ConfigureAwait(false);
                return;
            }

            // 202 Accepted with no body is the normal reply to notifications.
            var text = await SafeReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            DispatchJsonPayload(text);
        }
    }

    private async Task ReadSseStreamAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[MCP][HttpTransport.ReadSseStream] Reading SSE response from '{_logName}'");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var dataBuilder = new StringBuilder();
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line == null)
            {
                break;
            }

            if (line.Length == 0)
            {
                if (dataBuilder.Length > 0)
                {
                    DispatchJsonPayload(dataBuilder.ToString());
                    dataBuilder.Clear();
                }

                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (dataBuilder.Length > 0)
                {
                    dataBuilder.Append('\n');
                }

                dataBuilder.Append(line.AsSpan(5).TrimStart());
            }
            // "event:", "id:", "retry:" and comment lines are irrelevant here.
        }

        if (dataBuilder.Length > 0)
        {
            DispatchJsonPayload(dataBuilder.ToString());
        }
    }

    private void DispatchJsonPayload(string payload)
    {
        JsonObject? parsed = null;
        try
        {
            parsed = JsonNode.Parse(payload) as JsonObject;
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogWarning($"[MCP][HttpTransport.DispatchJsonPayload] '{_logName}' sent invalid JSON ({ex.Message}): {Truncate(payload, 300)}");
        }

        if (parsed != null)
        {
            MessageReceived?.Invoke(parsed);
        }
    }

    private static async Task<string> SafeReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private void RaiseClosed(string reason)
    {
        if (_closedRaised)
        {
            return;
        }

        _closedRaised = true;
        AutomatonDebug.Log($"[MCP][HttpTransport] Closed: {reason}");
        Closed?.Invoke(reason);
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength] + "…";
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        AutomatonDebug.Log($"[MCP][HttpTransport.DisposeAsync] Disposing transport for '{_logName}'");
        _httpClient.Dispose();
        return ValueTask.CompletedTask;
    }
}
