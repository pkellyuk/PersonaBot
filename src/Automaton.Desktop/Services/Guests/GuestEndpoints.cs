using System;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.Core.Services.Guests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Automaton.Desktop.Services.Guests;

/// <summary>
/// The <c>/guest/</c> routes: an invite's landing page, the Join that claims it, and
/// the chat page and socket for the browser holding it. See GUESTS.md.
/// </summary>
/// <remarks>
/// <para>
/// These are reachable from the open internet with no other gate, so each one is
/// written to grant nothing without a secret: the link token (claimable once) or the
/// guest cookie it was swapped for. Neither ever leads anywhere but the one chat.
/// </para>
/// <para>
/// Opening the link only shows the landing page. Claiming is a POST from its Join
/// button, because chat apps fetch links to draw previews and would otherwise use
/// up the invite before the guest saw it.
/// </para>
/// <para>
/// Paths are served at <c>/guest/...</c> both straight from the master and behind
/// the nginx location in <c>tools/webui/nginx-guest.conf</c>, which does not strip
/// the prefix, so redirects and the page's own URLs are the same either way.
/// </para>
/// </remarks>
public static class GuestEndpoints
{
    /// <summary>The guest cookie. Scoped to <c>/guest</c>, so it never reaches the WebUI.</summary>
    public const string CookieName = "automaton_guest";

    /// <summary>Where the routes live.</summary>
    public const string BasePath = "/guest";

    /// <summary>Maps the guest routes onto <paramref name="app"/>.</summary>
    public static void Map(IApplicationBuilder app, GuestInviteService invites, GuestHub hub)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(invites);
        ArgumentNullException.ThrowIfNull(hub);

        app.Map(BasePath, branch => branch.Run(context => HandleAsync(context, invites, hub)));
        AutomatonDebug.Log("GuestEndpoints.Map: guest routes mapped at /guest");
    }

    private static async Task HandleAsync(HttpContext context, GuestInviteService invites, GuestHub hub)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        AutomatonDebug.Log($"GuestEndpoints.HandleAsync: {context.Request.Method} {BasePath}{(path.StartsWith("/i/", StringComparison.Ordinal) ? "/i/<token>" + (path.EndsWith("/join", StringComparison.Ordinal) ? "/join" : string.Empty) : path)} from {ClientAddress(context)}");

        if (path.Length == 0)
        {
            // "/guest" with no slash: the page's relative URLs need the slash.
            context.Response.Redirect(BasePath + "/");
            return;
        }

        if (path == "/")
        {
            await HandleChatPageAsync(context, invites);
            return;
        }

        if (path == "/ws")
        {
            await HandleSocketAsync(context, invites, hub);
            return;
        }

        if (path.StartsWith("/i/", StringComparison.Ordinal))
        {
            var rest = path["/i/".Length..];
            if (rest.EndsWith("/join", StringComparison.Ordinal))
            {
                await HandleJoinAsync(context, invites, rest[..^"/join".Length]);
                return;
            }

            await HandleLandingAsync(context, invites, rest.TrimEnd('/'));
            return;
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await WriteHtmlAsync(context, GuestPages.Ended("There is nothing here."));
    }

    /// <summary>
    /// What a link shows. Grants nothing: the invite is claimed only by the Join POST.
    /// </summary>
    private static async Task HandleLandingAsync(HttpContext context, GuestInviteService invites, string token)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var invite = invites.FindByLinkToken(token);
        if (invite == null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await WriteHtmlAsync(context, GuestPages.Ended("This invite link is not valid. Check you have the whole link, or ask for a new one."));
            return;
        }

        switch (invite.StatusAt(invites.Now))
        {
            case GuestInviteStatus.Ended:
                context.Response.StatusCode = StatusCodes.Status410Gone;
                await WriteHtmlAsync(context, GuestPages.Ended("This invite has ended. Ask for a new one if you still need it."));
                return;

            case GuestInviteStatus.Joined:
            {
                // The browser that claimed it may follow the link again; it goes straight in.
                var mine = invites.Validate(context.Request.Cookies[CookieName]);
                if (mine != null && string.Equals(mine.Id, invite.Id, StringComparison.Ordinal))
                {
                    context.Response.Redirect(BasePath + "/");
                    return;
                }

                context.Response.StatusCode = StatusCodes.Status410Gone;
                await WriteHtmlAsync(context, GuestPages.Ended("This invite has already been used. Each invite link works once - ask for a new one."));
                return;
            }

            default:
                await WriteHtmlAsync(context, GuestPages.Landing(invite.GuestName));
                return;
        }
    }

    /// <summary>The Join button: claims the invite for this browser and sets its cookie.</summary>
    private static async Task HandleJoinAsync(HttpContext context, GuestInviteService invites, string token)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (!IsSameOrigin(context, requireOrigin: true))
        {
            AutomatonDebug.LogWarning($"GuestEndpoints.HandleJoinAsync: refused a join from origin '{context.Request.Headers.Origin}' for host '{context.Request.Host}'");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await WriteJsonAsync(context, new { ok = false, error = "That request did not come from the invite page." });
            return;
        }

        var result = invites.Claim(token, ClientAddress(context));
        if (!result.Ok || result.SessionToken == null || result.Invite == null)
        {
            context.Response.StatusCode = result.Invite == null ? StatusCodes.Status404NotFound : StatusCodes.Status410Gone;
            await WriteJsonAsync(context, new { ok = false, error = result.Error ?? "This invite cannot be used." });
            return;
        }

        var lifetime = result.Invite.ExpiresAt - invites.Now;
        context.Response.Cookies.Append(CookieName, result.SessionToken, new CookieOptions
        {
            // HttpOnly so nothing in the page - model output included - can read it.
            // Lax rather than Strict: a guest arriving from a link in another app is a
            // cross-site navigation, and Strict would hide the cookie from it.
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
            MaxAge = lifetime > TimeSpan.Zero ? lifetime : TimeSpan.Zero,
            Path = BasePath,
        });

        AutomatonDebug.Log($"GuestEndpoints.HandleJoinAsync: invite {result.Invite.Id} joined by '{result.Invite.GuestName}'");
        await WriteJsonAsync(context, new { ok = true, next = BasePath + "/" });
    }

    private static async Task HandleChatPageAsync(HttpContext context, GuestInviteService invites)
    {
        var invite = invites.Validate(context.Request.Cookies[CookieName]);
        if (invite == null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await WriteHtmlAsync(context, GuestPages.Ended("This chat is not open to you, or the invite has ended. Open your invite link again, or ask for a new one."));
            return;
        }

        await WriteHtmlAsync(context, GuestPages.Chat());
    }

    private static async Task HandleSocketAsync(HttpContext context, GuestInviteService invites, GuestHub hub)
    {
        var invite = invites.Validate(context.Request.Cookies[CookieName]);
        if (invite == null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // A socket is not covered by the same-origin rule, so a page elsewhere could
        // open one with the guest's cookie riding along. The Origin header says where
        // it came from.
        if (!IsSameOrigin(context, requireOrigin: true))
        {
            AutomatonDebug.LogWarning($"GuestEndpoints.HandleSocketAsync: refused a socket from origin '{context.Request.Headers.Origin}' for invite {invite.Id}");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await hub.RunConnectionAsync(socket, invite, ClientAddress(context), context.RequestAborted);
    }

    /// <summary>
    /// True when the request's Origin is this site. The Host header is what the
    /// browser asked for - nginx passes it through unchanged - so the two must agree.
    /// </summary>
    internal static bool IsSameOrigin(HttpContext context, bool requireOrigin)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (string.IsNullOrWhiteSpace(origin))
        {
            return !requireOrigin;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        var host = context.Request.Host;
        if (!host.HasValue)
        {
            return false;
        }

        if (!string.Equals(parsed.Host, host.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Without a port the Host header means the scheme's default.
        var originPort = parsed.Port;
        var hostPort = host.Port ?? (string.Equals(parsed.Scheme, "http", StringComparison.OrdinalIgnoreCase) ? 80 : 443);
        return originPort == hostPort;
    }

    /// <summary>The guest's address. Behind the proxy that is nginx's X-Real-IP; otherwise the socket's peer.</summary>
    private static string? ClientAddress(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (remote != null && IPAddress.IsLoopback(remote))
        {
            var forwarded = context.Request.Headers["X-Real-IP"].ToString();
            if (!string.IsNullOrWhiteSpace(forwarded) && forwarded.Length <= 64)
            {
                return forwarded.Trim();
            }
        }

        return remote?.ToString();
    }

    private static async Task WriteHtmlAsync(HttpContext context, string html)
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        SetCommonHeaders(context);

        // Everything the pages need is inline; nothing may be loaded from anywhere,
        // so model output cannot become a request to someone else's server.
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; " +
            "connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        await context.Response.WriteAsync(html);
    }

    private static async Task WriteJsonAsync(HttpContext context, object payload)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        SetCommonHeaders(context);
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }

    private static void SetCommonHeaders(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";

        // The link token is in the URL. No referrer means it never leaves in one.
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    }
}
