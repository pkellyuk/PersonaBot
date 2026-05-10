using System.Text.Json.Serialization;

namespace Automaton.Core.Interfaces;

public interface IRuntimeWebViewService
{
    Task<RuntimeWebViewState> OpenAsync(RuntimeWebViewOpenRequest request, CancellationToken cancellationToken = default);
    Task<RuntimeWebViewState> NavigateAsync(string url, CancellationToken cancellationToken = default);
    Task<RuntimeWebViewState> GetStateAsync(CancellationToken cancellationToken = default);
    Task<RuntimeWebViewEvalResult> ExecuteScriptAsync(string script, CancellationToken cancellationToken = default);
    Task<RuntimeWebViewSnapshot> SnapshotAsync(RuntimeWebViewSnapshotOptions? options = null, CancellationToken cancellationToken = default);
    Task<RuntimeWebViewState> CloseAsync(CancellationToken cancellationToken = default);
}

public sealed class RuntimeWebViewOpenRequest
{
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("html")]
    public string? Html { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }
}

public sealed class RuntimeWebViewSnapshotOptions
{
    [JsonPropertyName("includeHtml")]
    public bool IncludeHtml { get; set; } = true;

    [JsonPropertyName("includeText")]
    public bool IncludeText { get; set; } = true;

    [JsonPropertyName("maxChars")]
    public int MaxChars { get; set; } = 12000;
}

public sealed class RuntimeWebViewState
{
    [JsonPropertyName("isOpen")]
    public bool IsOpen { get; set; }

    [JsonPropertyName("isLoading")]
    public bool IsLoading { get; set; }

    [JsonPropertyName("readyState")]
    public string ReadyState { get; set; } = "complete";

    [JsonPropertyName("url")]
    public string Url { get; set; } = "about:blank";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "Automaton WebView";
}

public sealed class RuntimeWebViewEvalResult
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = "about:blank";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "Automaton WebView";

    [JsonPropertyName("jsonResult")]
    public string JsonResult { get; set; } = "null";
}

public sealed class RuntimeWebViewSnapshot
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = "about:blank";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "Automaton WebView";

    [JsonPropertyName("readyState")]
    public string ReadyState { get; set; } = "complete";

    [JsonPropertyName("html")]
    public string Html { get; set; } = string.Empty;

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}
