using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.Core.Services.WebUi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Automaton.Desktop.Services.WebUi;

/// <summary>
/// The browser-facing half of the master: a sign-in flow gated on a prompt at
/// the desktop, and the Shell plus its socket for browsers that have passed it.
/// </summary>
/// <remarks>
/// These endpoints share the master's existing Kestrel listener and certificate,
/// so enabling the WebUI opens no new port. The routes all sit under
/// <c>/webui</c> apart from <c>/</c>, keeping them clear of the <c>/ws</c> and
/// <c>/health</c> endpoints the slave protocol owns.
/// </remarks>
public static class WebUiEndpoints
{
    /// <summary>
    /// Name of the session cookie. Changing it signs every browser out, since
    /// the old cookie simply stops being read.
    /// </summary>
    public const string CookieName = "automaton_webui";

    /// <summary>
    /// Maps the WebUI routes onto <paramref name="app"/>.
    /// </summary>
    /// <param name="app">The master's application builder.</param>
    /// <param name="sessions">Issues and validates browser sessions.</param>
    /// <param name="hub">Fans the master's conversation out to connected browsers.</param>
    /// <summary>
    /// Ceiling on an uploaded attachment, matching the preparer's own limit.
    /// Checked before the body is read so an oversized upload is refused rather
    /// than buffered.
    /// </summary>
    private const long MaxUploadBytes = 32L * 1024 * 1024;

    /// <param name="features">
    /// The calendar and search the browser may reach. Optional: without it those
    /// two routes answer that the feature is unavailable rather than failing.
    /// </param>
    public static void Map(IApplicationBuilder app, WebUiSessionService sessions, WebUiHub hub, WebUiFeatures? features = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(hub);

        var served = features ?? WebUiFeatures.None;
        AutomatonDebug.Log(
            $"WebUiEndpoints.Map: calendar={(served.Calendar != null)}, scheduler={(served.Scheduler != null)}, search={(served.Search != null)}");

        app.Map("/webui/search", branch => branch.Run(context => HandleFeatureAsync(context, sessions, served, WebUiSearchEndpoints.HandleAsync)));
        app.Map("/webui/calendar", branch => branch.Run(context => HandleFeatureAsync(context, sessions, served, WebUiCalendarEndpoints.HandleAsync)));
        app.Map("/webui/attach", branch => branch.Run(context => HandleAttachAsync(context, sessions, hub)));
        app.Map("/webui/image", branch => branch.Run(context => HandleImageAsync(context, sessions, hub)));
        app.Map("/webui/audio", branch => branch.Run(context => HandleAudioAsync(context, sessions, hub)));
        app.Map("/webui/generated", branch => branch.Run(context => HandleGeneratedAsync(context, sessions, hub)));
        app.Map("/webui/pair", branch => branch.Run(context => HandlePairAsync(context, sessions)));
        app.Map("/webui/wait", branch => branch.Run(context => HandleWaitAsync(context, sessions)));
        app.Map("/webui/signout", branch => branch.Run(HandleSignOutAsync));
        app.Map("/webui/ws", branch => branch.Run(context => HandleSocketAsync(context, sessions, hub)));

        // Last, and only for the site root: a bare Map("") would swallow every
        // path that did not match above.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/" || context.Request.Path == "/index.html")
            {
                await HandleRootAsync(context, sessions);
                return;
            }

            await next(context);
        });
    }

    /// <summary>
    /// The Shell for a signed-in browser, the sign-in page otherwise. The Shell
    /// is never served to an unauthenticated caller - it is the master's view.
    /// </summary>
    private static async Task HandleRootAsync(HttpContext context, WebUiSessionService sessions)
    {
        if (!IsAuthenticated(context, sessions))
        {
            await WriteHtmlAsync(context, WebUiLoginPage.Html);
            return;
        }

        var shell = WebUiShell.TryGetHtml();
        if (shell is null)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsync("Web chat shell is unavailable in this build.");
            return;
        }

        await WriteHtmlAsync(context, shell);
    }

    /// <summary>
    /// Raises the desktop prompt and hands the browser the code to display while
    /// it waits. This grants nothing on its own.
    /// </summary>
    private static async Task HandlePairAsync(HttpContext context, WebUiSessionService sessions)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var request = sessions.BeginPairing(
            context.Connection.RemoteIpAddress?.ToString(),
            DescribeClient(context));

        await WriteJsonAsync(context, new { id = request.Id, code = request.Code });
    }

    /// <summary>
    /// Held open until the desktop answers or the attempt lapses. On approval the
    /// session cookie is set here, on this response.
    /// </summary>
    private static async Task HandleWaitAsync(HttpContext context, WebUiSessionService sessions)
    {
        var id = context.Request.Query["id"].ToString();
        if (!sessions.TryGetPending(id, out var request))
        {
            // Either never existed or already answered. Both mean "start over".
            await WriteJsonAsync(context, new { status = "expired" });
            return;
        }

        string? token;
        try
        {
            token = await request.Completion.WaitAsync(WebUiSessionService.PairingTimeout, context.RequestAborted);
        }
        catch (TimeoutException)
        {
            sessions.Deny(id);
            await WriteJsonAsync(context, new { status = "expired" });
            return;
        }
        catch (OperationCanceledException)
        {
            // The browser navigated away mid-wait; nothing to answer.
            return;
        }

        if (token is null)
        {
            await WriteJsonAsync(context, new { status = "denied" });
            return;
        }

        SetSessionCookie(context, token);
        await WriteJsonAsync(context, new { status = "approved" });
    }

    private static async Task HandleSignOutAsync(HttpContext context)
    {
        // Clears this browser only. Revoking every browser is a deliberate,
        // separate action taken at the desktop.
        context.Response.Cookies.Delete(CookieName);
        await WriteJsonAsync(context, new { status = "signedOut" });
    }

    /// <summary>
    /// Receives one uploaded file and stages it against the current chat.
    /// </summary>
    /// <remarks>
    /// Deliberately HTTP rather than the WebSocket: the socket's inbound frames
    /// are small by design, and a 32 MB attachment would have to be chunked and
    /// base64-inflated to travel that way. A plain body streams as-is.
    /// </remarks>
    private static async Task HandleAttachAsync(HttpContext context, WebUiSessionService sessions, WebUiHub hub)
    {
        if (!IsAuthenticated(context, sessions))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        // Refuse on the declared length before reading anything.
        if (context.Request.ContentLength is > MaxUploadBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            await WriteJsonAsync(context, new
            {
                accepted = false,
                error = $"That file is over the {MaxUploadBytes / (1024 * 1024)} MB attachment limit.",
            });
            return;
        }

        var fileName = context.Request.Query["name"].ToString();

        byte[] bytes;
        try
        {
            using var buffer = new MemoryStream();
            // A missing or lying Content-Length must not become unbounded memory,
            // so the copy is capped and one byte over the limit is a refusal.
            await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
            if (buffer.Length > MaxUploadBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await WriteJsonAsync(context, new
                {
                    accepted = false,
                    error = $"That file is over the {MaxUploadBytes / (1024 * 1024)} MB attachment limit.",
                });
                return;
            }

            bytes = buffer.ToArray();
        }
        catch (OperationCanceledException)
        {
            // The browser navigated away or cancelled mid-upload.
            return;
        }

        var result = await hub.AttachAsync(fileName, bytes);

        context.Response.StatusCode = result.Accepted
            ? StatusCodes.Status200OK
            : StatusCodes.Status400BadRequest;

        await WriteJsonAsync(context, new { accepted = result.Accepted, error = result.Error });
    }

    /// <summary>
    /// Serves one image out of the conversation on screen, by the id the
    /// transcript gave it.
    /// </summary>
    /// <remarks>
    /// Referenced rather than inlined because a transcript is pushed on every
    /// streamed delta - a screenshot carried in it would be re-sent per token.
    /// Fetched once and cached by the browser instead.
    /// </remarks>
    private static async Task HandleImageAsync(HttpContext context, WebUiSessionService sessions, WebUiHub hub)
    {
        if (!IsAuthenticated(context, sessions))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        // Everything after /webui/image, without its leading slash.
        var id = context.Request.Path.Value?.Trim('/') ?? string.Empty;

        // May go out to the owning device when the image belongs to a remote
        // conversation, which is why this is awaited rather than a lookup.
        var image = await hub.GetImageAsync(id);
        if (image is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var bytes = image.Bytes;
        context.Response.ContentType = image.MediaType;
        // The id is unique to the attachment and its bytes never change, so this
        // is fetched once however many times the transcript is re-rendered.
        context.Response.Headers.CacheControl = "private, max-age=3600, immutable";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
    }

    /// <summary>
    /// Serves a song generate_music made, by the file name the transcript gave it
    /// (MUSIC.md §5). Range requests are honoured so the browser's player can seek.
    /// </summary>
    private static async Task HandleAudioAsync(HttpContext context, WebUiSessionService sessions, WebUiHub hub)
    {
        if (!IsAuthenticated(context, sessions))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var name = Uri.UnescapeDataString(context.Request.Path.Value?.Trim('/') ?? string.Empty);
        var path = await hub.GetSongPathAsync(name);
        if (path is null)
        {
            AutomatonDebug.Log($"WebUiEndpoints.HandleAudioAsync: no song '{name}' in the conversation on show");
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        AutomatonDebug.Log($"WebUiEndpoints.HandleAudioAsync: serving {path}, range='{context.Request.Headers.Range}'");
        context.Response.Headers.CacheControl = "private, max-age=3600";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        await Results.File(path, AudioMediaType(path), enableRangeProcessing: true).ExecuteAsync(context);
    }

    /// <summary>
    /// Serves an image (or video) generate_image made, by the file name the transcript gave it.
    /// Range requests are honoured so a video can seek.
    /// </summary>
    private static async Task HandleGeneratedAsync(HttpContext context, WebUiSessionService sessions, WebUiHub hub)
    {
        if (!IsAuthenticated(context, sessions))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var name = Uri.UnescapeDataString(context.Request.Path.Value?.Trim('/') ?? string.Empty);
        var path = await hub.GetGeneratedPathAsync(name);
        if (path is null)
        {
            AutomatonDebug.Log($"WebUiEndpoints.HandleGeneratedAsync: no image '{name}' in the conversation on show");
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        AutomatonDebug.Log($"WebUiEndpoints.HandleGeneratedAsync: serving {path}");
        context.Response.Headers.CacheControl = "private, max-age=3600";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        await Results.File(path, GeneratedMediaType(path), enableRangeProcessing: true).ExecuteAsync(context);
    }

    private static string GeneratedMediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".avi" => "video/x-msvideo",
        _ => "image/png"
    };

    private static string AudioMediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".wav" => "audio/wav",
        ".flac" => "audio/flac",
        ".ogg" or ".opus" => "audio/ogg",
        ".m4a" or ".aac" => "audio/aac",
        _ => "audio/mpeg"
    };

    private static async Task HandleSocketAsync(HttpContext context, WebUiSessionService sessions, WebUiHub hub)
    {
        if (!IsAuthenticated(context, sessions))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await hub.RunConnectionAsync(
            socket,
            context.Connection.RemoteIpAddress?.ToString(),
            context.RequestAborted);
    }

    /// <summary>
    /// The search and calendar routes: gated on a paired session like every
    /// other route, then handed to their own handler with the master's services.
    /// </summary>
    private static async Task HandleFeatureAsync(
        HttpContext context,
        WebUiSessionService sessions,
        WebUiFeatures features,
        Func<HttpContext, WebUiFeatures, Task> handler)
    {
        if (!IsAuthenticated(context, sessions))
        {
            AutomatonDebug.Log($"WebUiEndpoints.HandleFeatureAsync: refused unauthenticated {context.Request.Path}");
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        await handler(context, features);
    }

    private static bool IsAuthenticated(HttpContext context, WebUiSessionService sessions) =>
        sessions.TryValidate(context.Request.Cookies[CookieName]);

    private static void SetSessionCookie(HttpContext context, string token)
    {
        context.Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            // HttpOnly keeps the token away from page script, so an injected
            // artifact in the transcript cannot read it. Strict blocks it from
            // riding along on cross-site requests. Secure is safe to require
            // because the master's listener is HTTPS-only.
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            IsEssential = true,
            MaxAge = WebUiSessionService.SessionLifetime,
            Path = "/",
        });
    }

    /// <summary>
    /// A short description of the caller for the desktop prompt. The User-Agent
    /// is attacker-controlled, so it is truncated here and HTML-escaped when
    /// shown.
    /// </summary>
    private static string DescribeClient(HttpContext context)
    {
        var agent = context.Request.Headers.UserAgent.ToString();
        if (string.IsNullOrWhiteSpace(agent))
        {
            return "Unknown browser";
        }

        const int maxLength = 120;
        return agent.Length <= maxLength ? agent : agent[..maxLength] + "…";
    }

    private static async Task WriteHtmlAsync(HttpContext context, string html)
    {
        context.Response.ContentType = "text/html; charset=utf-8";

        // The Shell renders model output. Deny it any external origin so a
        // prompt-injected <img> or <script> tag cannot become an exfiltration
        // channel, and deny framing so the page cannot be clickjacked.
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; " +
            "img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers.CacheControl = "no-store";

        await context.Response.WriteAsync(html);
    }

    private static async Task WriteJsonAsync(HttpContext context, object payload)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
}
