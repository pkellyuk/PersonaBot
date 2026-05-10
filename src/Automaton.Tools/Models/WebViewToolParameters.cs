using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public sealed class WebViewOpenToolParameters
{
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("html")]
    public string? Html { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }
}

public sealed class WebViewNavigateToolParameters
{
    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

public sealed class WebViewEvalToolParameters
{
    [JsonPropertyName("script")]
    public string? Script { get; set; }
}

public sealed class WebViewSnapshotToolParameters
{
    [JsonPropertyName("includeHtml")]
    public bool? IncludeHtml { get; set; }

    [JsonPropertyName("includeText")]
    public bool? IncludeText { get; set; }

    [JsonPropertyName("maxChars")]
    public int? MaxChars { get; set; }
}

public sealed class WebViewCloseToolParameters
{
}

public sealed class WebViewStatusToolParameters
{
}

public sealed class WebViewDomQueryToolParameters
{
    [JsonPropertyName("selector")]
    public string? Selector { get; set; }

    [JsonPropertyName("all")]
    public bool? All { get; set; }

    [JsonPropertyName("maxItems")]
    public int? MaxItems { get; set; }
}

public sealed class WebViewClickToolParameters
{
    [JsonPropertyName("selector")]
    public string? Selector { get; set; }
}

public sealed class WebViewTypeToolParameters
{
    [JsonPropertyName("selector")]
    public string? Selector { get; set; }

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("append")]
    public bool? Append { get; set; }
}

public sealed class WebViewScrollToolParameters
{
    [JsonPropertyName("selector")]
    public string? Selector { get; set; }

    [JsonPropertyName("top")]
    public int? Top { get; set; }

    [JsonPropertyName("left")]
    public int? Left { get; set; }

    [JsonPropertyName("behavior")]
    public string? Behavior { get; set; }
}

public sealed class WebViewSubmitToolParameters
{
    [JsonPropertyName("selector")]
    public string? Selector { get; set; }
}

public sealed class WebViewWaitForToolParameters
{
    [JsonPropertyName("selector")]
    public string? Selector { get; set; }

    [JsonPropertyName("timeoutMs")]
    public int? TimeoutMs { get; set; }

    [JsonPropertyName("pollIntervalMs")]
    public int? PollIntervalMs { get; set; }
}
