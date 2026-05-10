using System.Net.Http.Headers;
using System.Text;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

using Debug = AutomatonDebug;

/// <summary>
/// Tool for fetching HTTP(S) content from the web.
/// </summary>
public class WebFetchTool : BaseTool<WebFetchToolParameters>
{
    private const int DefaultTimeoutMs = 120000;
    private const int MaxTimeoutMs = 600000;
    private const int DefaultMaxChars = 20000;
    private const int MaxBodyChars = 100000;
    private static readonly HttpClient HttpClient = CreateHttpClient();

    public override string Id => "webfetch";

    public override string Description => "Fetches content from an HTTP or HTTPS URL and returns the response details and body for text responses. Prefer this tool for gathering code documentation, API references, and code samples before making goal-related code changes.";

    public override JsonSchema Parameters { get; }

    public WebFetchTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["url"] = Property("string", "The HTTP or HTTPS URL to fetch"),
                ["timeout"] = Property("integer", "Optional timeout in milliseconds (max 600000). Defaults to 120000."),
                ["maxChars"] = Property("integer", "Optional maximum number of response body characters to return (max 100000). Defaults to 20000.")
            },
            new List<string> { "url" }
        );
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebFetchToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log($"WebFetchTool.ExecuteInternalAsync: Entry - url={parameters.Url}");

        if (string.IsNullOrWhiteSpace(parameters.Url))
        {
            AutomatonDebug.LogError("[WebFetchTool.ExecuteInternalAsync] url is required");
            throw new ArgumentException("url is required");
        }

        if (!Uri.TryCreate(parameters.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            AutomatonDebug.LogError($"[WebFetchTool.ExecuteInternalAsync] Invalid URL: {parameters.Url}");
            throw new ArgumentException("url must be an absolute http or https URL");
        }

        var timeout = Math.Clamp(parameters.Timeout ?? DefaultTimeoutMs, 1, MaxTimeoutMs);
        var maxChars = Math.Clamp(parameters.MaxChars ?? DefaultMaxChars, 1, MaxBodyChars);

        await CheckPermissionAsync(context, uri);

        context.MetadataCallback?.Invoke("webfetch", new Dictionary<string, object>
        {
            ["url"] = uri.ToString(),
            ["status"] = "starting"
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Automaton", "1.0"));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        cts.CancelAfter(timeout);

        HttpResponseMessage response;
        try
        {
            response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        }
        catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
        {
            Debug.Log(Debug.DEBUG_ERROR, $"[WebFetchTool.ExecuteInternalAsync] Timed out fetching: {uri}");
            throw new TimeoutException($"Fetching {uri} timed out after {timeout}ms");
        }
        catch (Exception ex)
        {
            Debug.Log(Debug.DEBUG_ERROR, $"[WebFetchTool.ExecuteInternalAsync] Failed fetching {uri}: {ex.Message}");
            throw new InvalidOperationException($"Failed to fetch {uri}: {ex.Message}", ex);
        }

        using var _ = response;

        var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token);
        var contentType = response.Content.Headers.ContentType?.ToString() ?? "unknown";
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var contentLength = response.Content.Headers.ContentLength ?? bytes.LongLength;
        var isText = IsTextResponse(mediaType, bytes);
        var bodyReturned = false;
        var bodyTruncated = false;

        var output = new StringBuilder();
        output.AppendLine($"URL: {uri}");
        output.AppendLine($"Status: {(int)response.StatusCode} {response.ReasonPhrase}");
        output.AppendLine($"Content-Type: {contentType}");
        output.AppendLine($"Content-Length: {contentLength}");

        if (isText)
        {
            var body = DecodeBody(bytes, response.Content.Headers.ContentType?.CharSet);
            if (body.Length > maxChars)
            {
                body = body[..maxChars];
                bodyTruncated = true;
            }

            output.AppendLine();
            output.AppendLine("Body:");
            output.AppendLine(body);

            if (bodyTruncated)
            {
                output.AppendLine();
                output.AppendLine($"[Body truncated to {maxChars} characters]");
            }

            bodyReturned = true;
        }
        else
        {
            output.AppendLine();
            output.AppendLine("Body omitted because the response does not appear to be text.");
        }

        context.MetadataCallback?.Invoke("webfetch", new Dictionary<string, object>
        {
            ["url"] = uri.ToString(),
            ["status"] = "completed",
            ["statusCode"] = (int)response.StatusCode,
            ["contentType"] = contentType,
            ["bodyReturned"] = bodyReturned,
            ["bodyTruncated"] = bodyTruncated
        });

        return new ToolResult
        {
            Title = $"Fetched {uri.Host}",
            Output = output.ToString(),
            Metadata = new Dictionary<string, object>
            {
                ["url"] = uri.ToString(),
                ["statusCode"] = (int)response.StatusCode,
                ["reasonPhrase"] = response.ReasonPhrase ?? string.Empty,
                ["contentType"] = contentType,
                ["contentLength"] = contentLength,
                ["bodyReturned"] = bodyReturned,
                ["bodyTruncated"] = bodyTruncated
            }
        };
    }

    private static HttpClient CreateHttpClient()
    {
        return new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private async Task CheckPermissionAsync(ToolContext context, Uri uri)
    {
        if (context.AskPermissionCallback == null)
        {
            return;
        }

        var request = new PermissionRequest
        {
            Permission = "webfetch",
            Patterns = new List<string> { uri.ToString() },
            Always = new List<string> { uri.GetLeftPart(UriPartial.Authority) + "/*" },
            Metadata = new Dictionary<string, object>
            {
                ["url"] = uri.ToString(),
                ["host"] = uri.Host
            }
        };

        await context.AskPermissionCallback(request);
    }

    private static bool IsTextResponse(string? mediaType, byte[] bytes)
    {
        if (!string.IsNullOrWhiteSpace(mediaType))
        {
            if (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
                mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
                mediaType.Contains("javascript", StringComparison.OrdinalIgnoreCase) ||
                mediaType.Contains("svg", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return LooksLikeText(bytes);
    }

    private static bool LooksLikeText(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return true;
        }

        var sampleLength = Math.Min(bytes.Length, 512);
        for (var i = 0; i < sampleLength; i++)
        {
            var b = bytes[i];
            if (b == 0)
            {
                return false;
            }

            if (b < 0x09)
            {
                return false;
            }
        }

        return true;
    }

    private static string DecodeBody(byte[] bytes, string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset).GetString(bytes);
            }
            catch (ArgumentException)
            {
            }
        }

        return Encoding.UTF8.GetString(bytes);
    }
}
