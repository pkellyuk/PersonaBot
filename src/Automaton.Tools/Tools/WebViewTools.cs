using System.Text;
using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

public sealed class WebViewOpenTool : BaseTool<WebViewOpenToolParameters>
{
    private readonly IRuntimeWebViewService _runtimeWebViewService;

    public WebViewOpenTool(IRuntimeWebViewService runtimeWebViewService)
    {
        _runtimeWebViewService = runtimeWebViewService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["url"] = Property("string", "Optional HTTP or HTTPS URL to load in the webview."),
                ["html"] = Property("string", "Optional raw HTML to render directly in the webview."),
                ["title"] = Property("string", "Optional window title for the webview.")
            });
    }

    public override string Id => "webview_open";

    public override string Description => "Opens a visible desktop webview window and optionally loads a URL or HTML content into it.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebViewOpenToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Url) && string.IsNullOrWhiteSpace(parameters.Html))
        {
            parameters.Url = "about:blank";
        }

        await CheckPermissionAsync(context, parameters.Url);

        var state = await _runtimeWebViewService.OpenAsync(
            new RuntimeWebViewOpenRequest
            {
                Url = parameters.Url,
                Html = parameters.Html,
                Title = parameters.Title
            },
            context.CancellationToken);

        return new ToolResult
        {
            Title = "WebView opened",
            Output = BuildStateOutput(state),
            Metadata = CreateStateMetadata(state)
        };
    }

    private static string BuildStateOutput(RuntimeWebViewState state)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Open: {state.IsOpen}");
        sb.AppendLine($"Loading: {state.IsLoading}");
        sb.AppendLine($"ReadyState: {state.ReadyState}");
        sb.AppendLine($"Title: {state.Title}");
        sb.AppendLine($"URL: {state.Url}");
        return sb.ToString().TrimEnd();
    }

    private static Dictionary<string, object> CreateStateMetadata(RuntimeWebViewState state)
    {
        return new Dictionary<string, object>
        {
            ["isOpen"] = state.IsOpen,
            ["isLoading"] = state.IsLoading,
            ["readyState"] = state.ReadyState,
            ["url"] = state.Url,
            ["title"] = state.Title
        };
    }

    internal static async Task CheckPermissionAsync(ToolContext context, string? url)
    {
        if (context.AskPermissionCallback == null || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return;
        }

        var request = new PermissionRequest
        {
            Permission = "webview",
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
}

public sealed class WebViewNavigateTool : BaseTool<WebViewNavigateToolParameters>
{
    private readonly IRuntimeWebViewService _runtimeWebViewService;

    public WebViewNavigateTool(IRuntimeWebViewService runtimeWebViewService)
    {
        _runtimeWebViewService = runtimeWebViewService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["url"] = Property("string", "HTTP or HTTPS URL to navigate the existing webview to.")
            },
            new List<string> { "url" });
    }

    public override string Id => "webview_navigate";

    public override string Description => "Navigates the desktop webview to a new URL and returns immediately so the model can keep working while the page loads.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebViewNavigateToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Url))
        {
            throw new ArgumentException("url is required");
        }

        await WebViewOpenTool.CheckPermissionAsync(context, parameters.Url);
        var state = await _runtimeWebViewService.NavigateAsync(parameters.Url, context.CancellationToken);

        return new ToolResult
        {
            Title = "WebView navigated",
            Output = $"Title: {state.Title}{Environment.NewLine}URL: {state.Url}",
            Metadata = new Dictionary<string, object>
            {
                ["isOpen"] = state.IsOpen,
                ["isLoading"] = state.IsLoading,
                ["readyState"] = state.ReadyState,
                ["url"] = state.Url,
                ["title"] = state.Title
            }
        };
    }
}

public sealed class WebViewEvalTool : BaseTool<WebViewEvalToolParameters>
{
    private readonly IRuntimeWebViewService _runtimeWebViewService;

    public WebViewEvalTool(IRuntimeWebViewService runtimeWebViewService)
    {
        _runtimeWebViewService = runtimeWebViewService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["script"] = Property("string", "JavaScript to execute inside the currently loaded page.")
            },
            new List<string> { "script" });
    }

    public override string Id => "webview_eval_js";

    public override string Description => "Executes JavaScript inside the live desktop webview and returns the JSON-encoded result.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebViewEvalToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Script))
        {
            throw new ArgumentException("script is required");
        }

        var result = await _runtimeWebViewService.ExecuteScriptAsync(parameters.Script, context.CancellationToken);
        return new ToolResult
        {
            Title = "WebView JavaScript executed",
            Output = $"Title: {result.Title}{Environment.NewLine}URL: {result.Url}{Environment.NewLine}Result: {result.JsonResult}",
            Metadata = new Dictionary<string, object>
            {
                ["url"] = result.Url,
                ["title"] = result.Title,
                ["jsonResult"] = result.JsonResult
            }
        };
    }
}

public sealed class WebViewSnapshotTool : BaseTool<WebViewSnapshotToolParameters>
{
    private readonly IRuntimeWebViewService _runtimeWebViewService;

    public WebViewSnapshotTool(IRuntimeWebViewService runtimeWebViewService)
    {
        _runtimeWebViewService = runtimeWebViewService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["includeHtml"] = Property("boolean", "Whether to include the current page HTML. Defaults to true."),
                ["includeText"] = Property("boolean", "Whether to include the visible page text. Defaults to true."),
                ["maxChars"] = Property("integer", "Maximum number of characters to return for HTML and text fields. Defaults to 12000.")
            });
    }

    public override string Id => "webview_snapshot";

    public override string Description => "Returns the current webview URL, title, ready state, and a trimmed snapshot of page HTML and text.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebViewSnapshotToolParameters parameters, ToolContext context)
    {
        var snapshot = await _runtimeWebViewService.SnapshotAsync(
            new RuntimeWebViewSnapshotOptions
            {
                IncludeHtml = parameters.IncludeHtml ?? true,
                IncludeText = parameters.IncludeText ?? true,
                MaxChars = Math.Clamp(parameters.MaxChars ?? 12000, 250, 50000)
            },
            context.CancellationToken);

        var payload = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
        return new ToolResult
        {
            Title = "WebView snapshot",
            Output = payload,
            Metadata = new Dictionary<string, object>
            {
                ["url"] = snapshot.Url,
                ["title"] = snapshot.Title,
                ["readyState"] = snapshot.ReadyState,
                ["htmlLength"] = snapshot.Html.Length,
                ["textLength"] = snapshot.Text.Length
            }
        };
    }
}

public sealed class WebViewCloseTool : BaseTool<WebViewCloseToolParameters>
{
    private readonly IRuntimeWebViewService _runtimeWebViewService;

    public WebViewCloseTool(IRuntimeWebViewService runtimeWebViewService)
    {
        _runtimeWebViewService = runtimeWebViewService;
        Parameters = CreateSchema(new Dictionary<string, JsonSchemaProperty>());
    }

    public override string Id => "webview_close";

    public override string Description => "Hides the desktop webview window while keeping the session available for reopening later.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebViewCloseToolParameters parameters, ToolContext context)
    {
        var state = await _runtimeWebViewService.CloseAsync(context.CancellationToken);
        return new ToolResult
        {
            Title = "WebView hidden",
            Output = $"Open: {state.IsOpen}{Environment.NewLine}Title: {state.Title}{Environment.NewLine}URL: {state.Url}",
            Metadata = new Dictionary<string, object>
            {
                ["isOpen"] = state.IsOpen,
                ["isLoading"] = state.IsLoading,
                ["readyState"] = state.ReadyState,
                ["url"] = state.Url,
                ["title"] = state.Title
            }
        };
    }
}

public sealed class WebViewStatusTool : BaseTool<WebViewStatusToolParameters>
{
    private readonly IRuntimeWebViewService _runtimeWebViewService;

    public WebViewStatusTool(IRuntimeWebViewService runtimeWebViewService)
    {
        _runtimeWebViewService = runtimeWebViewService;
        Parameters = CreateSchema(new Dictionary<string, JsonSchemaProperty>());
    }

    public override string Id => "webview_status";

    public override string Description => "Returns the current webview open/loading state, readyState, URL, and title without waiting for page load.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebViewStatusToolParameters parameters, ToolContext context)
    {
        var state = await _runtimeWebViewService.GetStateAsync(context.CancellationToken);
        return new ToolResult
        {
            Title = "WebView status",
            Output = BuildOutput(state),
            Metadata = CreateMetadata(state)
        };
    }

    private static string BuildOutput(RuntimeWebViewState state)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Open: {state.IsOpen}");
        sb.AppendLine($"Loading: {state.IsLoading}");
        sb.AppendLine($"ReadyState: {state.ReadyState}");
        sb.AppendLine($"Title: {state.Title}");
        sb.AppendLine($"URL: {state.Url}");
        return sb.ToString().TrimEnd();
    }

    private static Dictionary<string, object> CreateMetadata(RuntimeWebViewState state)
    {
        return new Dictionary<string, object>
        {
            ["isOpen"] = state.IsOpen,
            ["isLoading"] = state.IsLoading,
            ["readyState"] = state.ReadyState,
            ["url"] = state.Url,
            ["title"] = state.Title
        };
    }
}

public sealed class WebViewDomQueryTool : BaseTool<WebViewDomQueryToolParameters>
{
    private readonly IRuntimeWebViewService _runtimeWebViewService;

    public WebViewDomQueryTool(IRuntimeWebViewService runtimeWebViewService)
    {
        _runtimeWebViewService = runtimeWebViewService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["selector"] = Property("string", "CSS selector to query."),
                ["all"] = Property("boolean", "When true, return multiple matches. Defaults to false."),
                ["maxItems"] = Property("integer", "Maximum number of matched elements to include when all=true. Defaults to 10.")
            },
            new List<string> { "selector" });
    }

    public override string Id => "webview_dom_query";

    public override string Description => "Queries the current page DOM by CSS selector and returns structured details about matching elements.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebViewDomQueryToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Selector))
        {
            throw new ArgumentException("selector is required");
        }

        var selector = WebViewToolScriptSupport.ToJsStringLiteral(parameters.Selector);
        var maxItems = Math.Clamp(parameters.MaxItems ?? 10, 1, 50);
        var all = parameters.All ?? false;
        var script = $$"""
            (() => {
                const selector = {{selector}};
                const all = {{WebViewToolScriptSupport.ToJsBool(all)}};
                const maxItems = {{maxItems}};
                const nodes = all
                    ? Array.from(document.querySelectorAll(selector)).slice(0, maxItems)
                    : Array.from(document.querySelectorAll(selector)).slice(0, 1);

                const items = nodes.map((el, index) => ({
                    index,
                    tagName: el.tagName || "",
                    id: el.id || "",
                    className: typeof el.className === "string" ? el.className : "",
                    text: (el.innerText || el.textContent || "").trim().slice(0, 500),
                    value: "value" in el ? String(el.value ?? "") : "",
                    href: el.href || "",
                    visible: !!(el.offsetWidth || el.offsetHeight || el.getClientRects().length),
                    disabled: !!el.disabled,
                    rect: (() => {
                        const r = el.getBoundingClientRect();
                        return { x: r.x, y: r.y, width: r.width, height: r.height };
                    })()
                }));

                return JSON.stringify({
                    selector,
                    count: items.length,
                    items
                });
            })();
            """;

        var result = await _runtimeWebViewService.ExecuteScriptAsync(script, context.CancellationToken);
        return WebViewToolScriptSupport.CreateJsonResult("WebView DOM query", result);
    }
}

public sealed class WebViewClickTool : BaseTool<WebViewClickToolParameters>
{
    private readonly IRuntimeWebViewService _runtimeWebViewService;

    public WebViewClickTool(IRuntimeWebViewService runtimeWebViewService)
    {
        _runtimeWebViewService = runtimeWebViewService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["selector"] = Property("string", "CSS selector for the element to click.")
            },
            new List<string> { "selector" });
    }

    public override string Id => "webview_click";

    public override string Description => "Clicks the first element matching the CSS selector in the current page.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebViewClickToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Selector))
        {
            throw new ArgumentException("selector is required");
        }

        var selector = WebViewToolScriptSupport.ToJsStringLiteral(parameters.Selector);
        var script = $$"""
            (() => {
                const selector = {{selector}};
                const el = document.querySelector(selector);
                if (!el) {
                    return JSON.stringify({ ok: false, error: "Element not found", selector });
                }

                el.scrollIntoView({ block: "center", inline: "center", behavior: "instant" });
                el.click();

                return JSON.stringify({
                    ok: true,
                    selector,
                    tagName: el.tagName || "",
                    text: (el.innerText || el.textContent || "").trim().slice(0, 300)
                });
            })();
            """;

        var result = await _runtimeWebViewService.ExecuteScriptAsync(script, context.CancellationToken);
        return WebViewToolScriptSupport.CreateJsonResult("WebView click", result);
    }
}

public sealed class WebViewTypeTool : BaseTool<WebViewTypeToolParameters>
{
    private readonly IRuntimeWebViewService _runtimeWebViewService;

    public WebViewTypeTool(IRuntimeWebViewService runtimeWebViewService)
    {
        _runtimeWebViewService = runtimeWebViewService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["selector"] = Property("string", "CSS selector for the input, textarea, or contenteditable element."),
                ["text"] = Property("string", "Text to assign to the element."),
                ["append"] = Property("boolean", "When true, append instead of replacing. Defaults to false.")
            },
            new List<string> { "selector", "text" });
    }

    public override string Id => "webview_type";

    public override string Description => "Sets or appends text in an input, textarea, or contenteditable element and dispatches input/change events.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebViewTypeToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Selector))
        {
            throw new ArgumentException("selector is required");
        }

        if (parameters.Text == null)
        {
            throw new ArgumentException("text is required");
        }

        var selector = WebViewToolScriptSupport.ToJsStringLiteral(parameters.Selector);
        var text = WebViewToolScriptSupport.ToJsStringLiteral(parameters.Text);
        var append = WebViewToolScriptSupport.ToJsBool(parameters.Append ?? false);
        var script = $$"""
            (() => {
                const selector = {{selector}};
                const incoming = {{text}};
                const append = {{append}};
                const el = document.querySelector(selector);
                if (!el) {
                    return JSON.stringify({ ok: false, error: "Element not found", selector });
                }

                const current = "value" in el
                    ? String(el.value ?? "")
                    : (el.isContentEditable ? String(el.innerText ?? "") : "");
                const next = append ? current + incoming : incoming;

                if ("value" in el) {
                    el.focus();
                    el.value = next;
                } else if (el.isContentEditable) {
                    el.focus();
                    el.innerText = next;
                } else {
                    return JSON.stringify({ ok: false, error: "Element is not text-editable", selector });
                }

                el.dispatchEvent(new Event("input", { bubbles: true }));
                el.dispatchEvent(new Event("change", { bubbles: true }));

                return JSON.stringify({
                    ok: true,
                    selector,
                    valueLength: next.length
                });
            })();
            """;

        var result = await _runtimeWebViewService.ExecuteScriptAsync(script, context.CancellationToken);
        return WebViewToolScriptSupport.CreateJsonResult("WebView type", result);
    }
}

public sealed class WebViewScrollTool : BaseTool<WebViewScrollToolParameters>
{
    private readonly IRuntimeWebViewService _runtimeWebViewService;

    public WebViewScrollTool(IRuntimeWebViewService runtimeWebViewService)
    {
        _runtimeWebViewService = runtimeWebViewService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["selector"] = Property("string", "Optional CSS selector for a scrollable container. When omitted, the page is scrolled."),
                ["top"] = Property("integer", "Vertical scroll target or delta. Defaults to 0."),
                ["left"] = Property("integer", "Horizontal scroll target or delta. Defaults to 0."),
                ["behavior"] = Property("string", "Scroll behavior: auto, instant, or smooth.", new List<string> { "auto", "instant", "smooth" })
            });
    }

    public override string Id => "webview_scroll";

    public override string Description => "Scrolls the page or a matching element to the requested position.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebViewScrollToolParameters parameters, ToolContext context)
    {
        var selector = parameters.Selector != null
            ? WebViewToolScriptSupport.ToJsStringLiteral(parameters.Selector)
            : "null";
        var top = parameters.Top ?? 0;
        var left = parameters.Left ?? 0;
        var behavior = WebViewToolScriptSupport.ToJsStringLiteral(parameters.Behavior ?? "auto");
        var script = $$"""
            (() => {
                const selector = {{selector}};
                const top = {{top}};
                const left = {{left}};
                const behavior = {{behavior}};
                const target = selector ? document.querySelector(selector) : window;

                if (!target) {
                    return JSON.stringify({ ok: false, error: "Scrollable target not found", selector });
                }

                if (target === window) {
                    window.scrollTo({ top, left, behavior });
                    return JSON.stringify({ ok: true, target: "window", top: window.scrollY, left: window.scrollX });
                }

                target.scrollTo({ top, left, behavior });
                return JSON.stringify({
                    ok: true,
                    target: selector,
                    top: target.scrollTop || 0,
                    left: target.scrollLeft || 0
                });
            })();
            """;

        var result = await _runtimeWebViewService.ExecuteScriptAsync(script, context.CancellationToken);
        return WebViewToolScriptSupport.CreateJsonResult("WebView scroll", result);
    }
}

public sealed class WebViewSubmitTool : BaseTool<WebViewSubmitToolParameters>
{
    private readonly IRuntimeWebViewService _runtimeWebViewService;

    public WebViewSubmitTool(IRuntimeWebViewService runtimeWebViewService)
    {
        _runtimeWebViewService = runtimeWebViewService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["selector"] = Property("string", "Optional CSS selector for a form or submit control. When omitted, the active element is used.")
            });
    }

    public override string Id => "webview_submit";

    public override string Description => "Submits a form by selector or using the active element's nearest form.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebViewSubmitToolParameters parameters, ToolContext context)
    {
        var selector = parameters.Selector != null
            ? WebViewToolScriptSupport.ToJsStringLiteral(parameters.Selector)
            : "null";

        var script = $$"""
            (() => {
                const selector = {{selector}};
                let target = selector ? document.querySelector(selector) : document.activeElement;
                if (!target) {
                    return JSON.stringify({ ok: false, error: "No target available for submit" });
                }

                let form = null;
                if (target.tagName === "FORM") {
                    form = target;
                } else if (typeof target.closest === "function") {
                    form = target.closest("form");
                }

                if (form) {
                    if (typeof form.requestSubmit === "function") {
                        form.requestSubmit();
                    } else {
                        form.submit();
                    }

                    return JSON.stringify({
                        ok: true,
                        submitted: "form",
                        action: form.action || "",
                        method: form.method || "get"
                    });
                }

                if (typeof target.click === "function") {
                    target.click();
                    return JSON.stringify({
                        ok: true,
                        submitted: "click",
                        tagName: target.tagName || ""
                    });
                }

                return JSON.stringify({ ok: false, error: "Target is not submittable" });
            })();
            """;

        var result = await _runtimeWebViewService.ExecuteScriptAsync(script, context.CancellationToken);
        return WebViewToolScriptSupport.CreateJsonResult("WebView submit", result);
    }
}

public sealed class WebViewWaitForTool : BaseTool<WebViewWaitForToolParameters>
{
    private readonly IRuntimeWebViewService _runtimeWebViewService;

    public WebViewWaitForTool(IRuntimeWebViewService runtimeWebViewService)
    {
        _runtimeWebViewService = runtimeWebViewService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["selector"] = Property("string", "CSS selector to wait for."),
                ["timeoutMs"] = Property("integer", "Maximum time to wait in milliseconds. Defaults to 10000."),
                ["pollIntervalMs"] = Property("integer", "Polling interval in milliseconds. Defaults to 250.")
            },
            new List<string> { "selector" });
    }

    public override string Id => "webview_wait_for";

    public override string Description => "Waits until a matching visible DOM element appears or the timeout expires.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(WebViewWaitForToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Selector))
        {
            throw new ArgumentException("selector is required");
        }

        var timeoutMs = Math.Clamp(parameters.TimeoutMs ?? 10000, 100, 120000);
        var pollIntervalMs = Math.Clamp(parameters.PollIntervalMs ?? 250, 50, 5000);
        var selector = WebViewToolScriptSupport.ToJsStringLiteral(parameters.Selector);

        var startedAt = DateTime.UtcNow;
        while (DateTime.UtcNow - startedAt < TimeSpan.FromMilliseconds(timeoutMs))
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            var result = await _runtimeWebViewService.ExecuteScriptAsync(
                $$"""
                (() => {
                    const selector = {{selector}};
                    const el = document.querySelector(selector);
                    if (!el) {
                        return JSON.stringify({ found: false, selector });
                    }

                    const visible = !!(el.offsetWidth || el.offsetHeight || el.getClientRects().length);
                    return JSON.stringify({
                        found: visible,
                        selector,
                        tagName: el.tagName || "",
                        text: (el.innerText || el.textContent || "").trim().slice(0, 300)
                    });
                })();
                """,
                context.CancellationToken);

            var decoded = WebViewToolScriptSupport.DecodeJavascriptStringPayload(result.JsonResult);
            using var document = JsonDocument.Parse(decoded);
            var root = document.RootElement;
            if (root.TryGetProperty("found", out var foundElement) && foundElement.ValueKind == JsonValueKind.True)
            {
                return new ToolResult
                {
                    Title = "WebView wait satisfied",
                    Output = decoded,
                    Metadata = new Dictionary<string, object>
                    {
                        ["url"] = result.Url,
                        ["title"] = result.Title,
                        ["matched"] = true
                    }
                };
            }

            await Task.Delay(pollIntervalMs, context.CancellationToken);
        }

        return new ToolResult
        {
            Title = "WebView wait timed out",
            Output = JsonSerializer.Serialize(new
            {
                matched = false,
                selector = parameters.Selector,
                timeoutMs
            }, new JsonSerializerOptions { WriteIndented = true }),
            Metadata = new Dictionary<string, object>
            {
                ["matched"] = false,
                ["selector"] = parameters.Selector ?? string.Empty,
                ["timeoutMs"] = timeoutMs
            }
        };
    }
}

internal static class WebViewToolScriptSupport
{
    public static string ToJsStringLiteral(string value)
    {
        return JsonSerializer.Serialize(value);
    }

    public static string ToJsBool(bool value)
    {
        return value ? "true" : "false";
    }

    public static ToolResult CreateJsonResult(string title, RuntimeWebViewEvalResult result)
    {
        var decoded = DecodeJavascriptStringPayload(result.JsonResult);
        return new ToolResult
        {
            Title = title,
            Output = decoded,
            Metadata = new Dictionary<string, object>
            {
                ["url"] = result.Url,
                ["title"] = result.Title,
                ["jsonResult"] = decoded
            }
        };
    }

    public static string DecodeJavascriptStringPayload(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null")
        {
            return "{}";
        }

        try
        {
            return JsonSerializer.Deserialize<string>(raw) ?? raw;
        }
        catch
        {
            return raw;
        }
    }
}
