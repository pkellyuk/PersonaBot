using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Services;
using Automaton.Mcp.Client;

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
    private readonly int? _maximumMessageCharacters;
    private readonly Dictionary<string, List<(string Header, string[] Path)>> _toolHeaders = new(StringComparer.Ordinal);
    public string? NegotiatedProtocolVersion { get; set; }

    private string? _sessionId;
    private bool _closedRaised;
    private bool _disposed;

    public event Action<JsonObject>? MessageReceived;
    public event Action<string>? Closed;

    public HttpTransport(string url, IReadOnlyDictionary<string, string> headers, string logName, int? maximumMessageCharacters = null)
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
        _maximumMessageCharacters = maximumMessageCharacters;
        _httpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = maximumMessageCharacters == null })
        {
            // Individual requests are governed by the caller's CancellationToken; this is a backstop.
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[MCP][HttpTransport.StartAsync] Transport ready for '{_logName}' -> {(_maximumMessageCharacters == null ? _endpoint.ToString() : _endpoint.GetLeftPart(UriPartial.Path))}");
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

        var version = message["params"]?["_meta"]?["io.modelcontextprotocol/protocolVersion"]?.GetValue<string>();
        var modern = version == "2026-07-28";
        if (_maximumMessageCharacters != null)
        {
            request.Headers.Remove("MCP-Protocol-Version");
            request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", version ?? NegotiatedProtocolVersion ?? "2025-11-25");
            if (modern)
            {
                request.Headers.Remove("Mcp-Session-Id");
                request.Headers.TryAddWithoutValidation("Mcp-Method", message["method"]?.GetValue<string>());
                if (message["params"]?["name"] is JsonNode name)
                {
                    var toolName = name.GetValue<string>();
                    request.Headers.TryAddWithoutValidation("Mcp-Name", HeaderValue(toolName));
                    if (_toolHeaders.TryGetValue(toolName, out var fields))
                    foreach (var field in fields)
                    {
                        JsonNode? value = message["params"]?["arguments"];
                        foreach (var part in field.Path) value = (value as JsonObject)?[part];
                        if (value == null) continue;
                        var element = JsonSerializer.SerializeToElement(value);
                        var text = element.ValueKind switch
                        {
                            JsonValueKind.String => element.GetString()!,
                            JsonValueKind.True => "true", JsonValueKind.False => "false",
                            JsonValueKind.Number when element.TryGetInt64(out var number) && Math.Abs((decimal)number) <= 9007199254740991m => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            _ => throw new InvalidDataException("An MCP header parameter is not a supported primitive value.")
                        };
                        request.Headers.TryAddWithoutValidation("Mcp-Param-" + field.Header, HeaderValue(text));
                    }
                }
            }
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
            if (!modern && response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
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
                if (_maximumMessageCharacters != null)
                {
                    // Deliver a correlated protocol error to discovery; authentication and
                    // non-protocol HTTP failures must retain their HTTP classification.
                    if ((int)response.StatusCode is 400 or 404 or 405)
                    {
                        try
                        {
                            if (JsonNode.Parse(body) is JsonObject error && error["error"] is JsonObject &&
                                error["id"]?.ToJsonString() == message["id"]?.ToJsonString())
                            { MessageReceived?.Invoke(error); return; }
                        }
                        catch (JsonException) { }
                    }
                    throw new McpHttpException((int)response.StatusCode, $"MCP server '{_logName}' returned HTTP {(int)response.StatusCode}.");
                }
                throw new InvalidOperationException(
                    $"MCP server '{_logName}' returned HTTP {(int)response.StatusCode}: {Truncate(body, 500)}");
            }

            var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (contentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await ReadSseStreamAsync(response, cancellationToken, _maximumMessageCharacters == null ? null : message["id"]?.ToJsonString()).ConfigureAwait(false);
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

    private async Task ReadSseStreamAsync(HttpResponseMessage response, CancellationToken cancellationToken, string? requestId)
    {
        AutomatonDebug.Log($"[MCP][HttpTransport.ReadSseStream] Reading SSE response from '{_logName}'");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var bounded = _maximumMessageCharacters is int max ? new BoundedMcpLines(reader, max) : null;
        long readCharacters = 0;

        var dataBuilder = new StringBuilder();
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = bounded == null ? await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) : await bounded.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line == null)
            {
                break;
            }
            readCharacters += line.Length;
            if (_maximumMessageCharacters is int maximum && readCharacters > maximum) throw new IOException("MCP SSE response exceeded its character budget.");

            if (line.Length == 0)
            {
                if (dataBuilder.Length > 0)
                {
                    var payload = dataBuilder.ToString();
                    DispatchJsonPayload(payload);
                    dataBuilder.Clear();
                    if (requestId != null && JsonNode.Parse(payload) is JsonObject reply && reply["method"] == null && reply["id"]?.ToJsonString() == requestId) return;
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

    private async Task<string> SafeReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await BoundedMcpText.ReadBodyAsync(response.Content, _maximumMessageCharacters, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (_maximumMessageCharacters == null)
        {
            return string.Empty;
        }
    }

    private static string HeaderValue(string value)
    {
        if (value.Length > 4096) throw new InvalidDataException("An MCP header parameter exceeds the header budget.");
        return value.Any(c => c < 32 || c > 126) || value.Trim().Length != value.Length || value.StartsWith("=?base64?", StringComparison.Ordinal) && value.EndsWith("?=", StringComparison.Ordinal)
            ? "=?base64?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) + "?=" : value;
    }

    public List<McpToolInfo> SetToolSchemas(IReadOnlyList<McpToolInfo> tools)
    {
        _toolHeaders.Clear();
        var accepted = new List<McpToolInfo>();
        foreach (var tool in tools)
        {
            var fields = new List<(string Header, string[] Path)>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try { Walk(tool.InputSchema, [], true); }
            catch (InvalidDataException) { AutomatonDebug.LogWarning($"MCP tool '{tool.Name}' omitted because its parameter-header schema is invalid."); continue; }
            _toolHeaders[tool.Name] = fields; accepted.Add(tool);

            void Walk(JsonElement node, string[] path, bool reachable)
            {
                if (node.ValueKind == JsonValueKind.Object)
                {
                    if (node.TryGetProperty("x-mcp-header", out var header))
                    {
                        var text = header.ValueKind == JsonValueKind.String ? header.GetString()! : "";
                        if (!reachable || path.Length == 0 || text.Length is < 1 or > 80 ||
                            text.Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c)) || !names.Add(text) ||
                            !node.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() is not ("string" or "integer" or "boolean"))
                            throw new InvalidDataException("Invalid MCP parameter-header annotation.");
                        fields.Add((text, path));
                    }
                    foreach (var property in node.EnumerateObject())
                        if (property.Name == "properties" && property.Value.ValueKind == JsonValueKind.Object)
                            foreach (var child in property.Value.EnumerateObject()) Walk(child.Value, [.. path, child.Name], reachable);
                        else if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) Walk(property.Value, path, false);
                }
                else if (node.ValueKind == JsonValueKind.Array)
                    foreach (var child in node.EnumerateArray()) Walk(child, path, false);
            }
        }
        return accepted;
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

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AutomatonDebug.Log($"[MCP][HttpTransport.DisposeAsync] Disposing transport for '{_logName}'");
        if (_maximumMessageCharacters != null && _sessionId != null)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Delete, _endpoint);
                foreach (var header in _headers) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
                request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", NegotiatedProtocolVersion ?? "2025-06-18");
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token).ConfigureAwait(false);
            }
            catch (Exception) { /* Session deletion is best effort; local HTTP ownership still ends here. */ }
        }
        _httpClient.Dispose();
    }
}
