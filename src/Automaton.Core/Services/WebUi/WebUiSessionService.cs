using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Automaton.Core.Services.WebUi;

/// <summary>
/// Issues and validates the cookies that let a browser reach the master's WebUI.
/// </summary>
/// <remarks>
/// <para>
/// A browser with no cookie cannot let itself in. It raises a <em>pairing
/// request</em>, which surfaces as a prompt on the master's desktop UI; only a
/// human clicking Approve there mints a token. That is the whole trust model,
/// so two properties matter:
/// </para>
/// <list type="bullet">
///   <item><description>
///     The browser is shown a six-digit code that the desktop prompt repeats. An
///     attacker on the LAN can raise a request at the same moment you raise
///     yours, but they cannot make their code match the one on your screen - so
///     "approve whatever just popped up" stays safe.
///   </description></item>
///   <item><description>
///     Only a SHA-256 of the token is persisted. A stolen <c>config.db</c> yields
///     hashes, not working cookies.
///   </description></item>
/// </list>
/// </remarks>
public sealed class WebUiSessionService
{
    /// <summary>How long an unanswered desktop prompt stays live.</summary>
    public static readonly TimeSpan PairingTimeout = TimeSpan.FromMinutes(2);

    /// <summary>How long an approved browser stays signed in.</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(90);

    /// <summary>
    /// Ceiling on simultaneously pending prompts, so an unattended master cannot
    /// be driven out of memory by a script hammering the pairing endpoint.
    /// </summary>
    private const int MaxPendingRequests = 8;

    private readonly IWebUiSessionStore _store;
    private readonly ConcurrentDictionary<string, PendingPairing> _pending = new(StringComparer.Ordinal);

    /// <summary>
    /// Raised when a browser asks to pair. The desktop UI subscribes to this and
    /// shows the approve/deny prompt; nothing else completes the request.
    /// </summary>
    public event EventHandler<WebUiPairingRequest>? PairingRequested;

    public WebUiSessionService(IWebUiSessionStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Convenience overload backing sessions with the master's config database.</summary>
    public WebUiSessionService(ConfigDatabase database)
        : this(new ConfigDatabaseWebUiSessionStore(database))
    {
    }

    /// <summary>
    /// Starts a pairing attempt and notifies the desktop. The returned request
    /// carries the code to show in the browser; awaiting
    /// <see cref="WebUiPairingRequest.Completion"/> yields the cookie token on
    /// approval, or <see langword="null"/> on denial or timeout.
    /// </summary>
    /// <param name="remoteHost">Caller's address, shown in the prompt.</param>
    /// <param name="label">Human description (browser and platform), shown in the prompt.</param>
    public WebUiPairingRequest BeginPairing(string? remoteHost, string? label)
    {
        PrunePending();

        if (_pending.Count >= MaxPendingRequests)
        {
            AutomatonDebug.LogWarning($"WebUiSessionService.BeginPairing: refusing, {_pending.Count} requests already pending");
            var refused = new WebUiPairingRequest(CreateId(), "------", remoteHost, label, DateTimeOffset.UtcNow);
            refused.Reject();
            return refused;
        }

        var request = new WebUiPairingRequest(CreateId(), CreateCode(), remoteHost, label, DateTimeOffset.UtcNow);
        _pending[request.Id] = new PendingPairing(request);

        AutomatonDebug.Log($"WebUiSessionService.BeginPairing: id={request.Id} host={remoteHost} label={label}");
        PairingRequested?.Invoke(this, request);
        return request;
    }

    /// <summary>
    /// Approves a pending request, persists the new session and completes the
    /// waiting browser with its cookie token.
    /// </summary>
    /// <returns>The token to set as a cookie, or <see langword="null"/> if the request had already lapsed.</returns>
    public string? Approve(string requestId)
    {
        if (!_pending.TryGetValue(requestId, out var pending))
        {
            AutomatonDebug.LogWarning($"WebUiSessionService.Approve: unknown or lapsed request id={requestId}");
            return null;
        }

        // Already answered. Approving twice must not mint a second session - the
        // desktop can be clicked again while the browser is still collecting.
        if (pending.Request.Completion.IsCompleted)
        {
            AutomatonDebug.LogWarning($"WebUiSessionService.Approve: request id={requestId} was already answered");
            return null;
        }

        var token = CreateToken();
        var now = DateTimeOffset.UtcNow;

        _store.Insert(new WebUiSessionRecord(
            HashToken(token),
            pending.Request.Label ?? "Browser",
            pending.Request.RemoteHost,
            now,
            now + SessionLifetime,
            now));

        pending.Request.Complete(token);
        AutomatonDebug.Log($"WebUiSessionService.Approve: granted session for id={requestId}");
        return token;
    }

    /// <summary>
    /// Finds a pairing attempt by id. The browser raises the request and polls
    /// for its outcome in two separate calls - it has to display the code while
    /// it waits - so the second call arrives with only the id and needs to rejoin
    /// the attempt.
    /// </summary>
    /// <remarks>
    /// An already-answered attempt is still returned, and deliberately so. The
    /// desktop can be clicked before the browser's poll has even reached the
    /// server; dropping the record at that moment would tell a browser its
    /// request had lapsed while its session sat freshly minted in the database.
    /// Answered records are cleared by <see cref="PrunePending"/> on age instead.
    /// </remarks>
    public bool TryGetPending(string requestId, out WebUiPairingRequest request)
    {
        if (!string.IsNullOrWhiteSpace(requestId) && _pending.TryGetValue(requestId, out var pending))
        {
            request = pending.Request;
            return true;
        }

        request = null!;
        return false;
    }

    /// <summary>Denies a pending request, releasing the waiting browser immediately.</summary>
    public void Deny(string requestId)
    {
        if (_pending.TryGetValue(requestId, out var pending) && pending.Request.Reject())
        {
            AutomatonDebug.Log($"WebUiSessionService.Deny: denied id={requestId}");
        }
    }

    /// <summary>
    /// Checks a cookie token against the stored sessions, refreshing the row's
    /// last-seen stamp on a hit. Expired rows are deleted rather than accepted.
    /// </summary>
    public bool TryValidate(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var hash = HashToken(token);
        var session = _store.Find(hash);
        if (session is null)
        {
            return false;
        }

        if (session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _store.Delete(hash);
            AutomatonDebug.Log("WebUiSessionService.TryValidate: dropped expired session");
            return false;
        }

        _store.Touch(hash, DateTimeOffset.UtcNow);
        return true;
    }

    /// <summary>Lists the browsers currently holding a valid session, newest first.</summary>
    public IReadOnlyList<WebUiSessionInfo> ListSessions()
    {
        return _store.List()
            .Select(record => new WebUiSessionInfo(
                record.Label,
                record.RemoteHost,
                record.CreatedAt,
                record.LastSeenAt))
            .ToList();
    }

    /// <summary>
    /// Signs every browser out. Sessions live only in this table, so the delete
    /// is the revocation - any cookie still in a browser stops validating at once.
    /// </summary>
    public int RevokeAll()
    {
        var removed = _store.DeleteAll();
        AutomatonDebug.Log($"WebUiSessionService.RevokeAll: revoked {removed} session(s)");
        return removed;
    }

    /// <summary>
    /// Drops attempts older than <see cref="PairingTimeout"/>, whether or not
    /// they were answered - an unanswered one is rejected on the way out, and an
    /// answered one has by then had its whole window to be collected.
    /// </summary>
    private void PrunePending()
    {
        var cutoff = DateTimeOffset.UtcNow - PairingTimeout;
        foreach (var entry in _pending.ToArray())
        {
            if (entry.Value.Request.RequestedAt <= cutoff && _pending.TryRemove(entry.Key, out var stale))
            {
                stale.Request.Reject();
            }
        }
    }

    private static string CreateId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static string CreateToken() => Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    /// <summary>Six digits, drawn without modulo bias so every code is equally likely.</summary>
    private static string CreateCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);

    internal static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record PendingPairing(WebUiPairingRequest Request);
}

/// <summary>
/// One browser's attempt to pair, from the moment it asks until the desktop
/// answers or <see cref="WebUiSessionService.PairingTimeout"/> elapses.
/// </summary>
public sealed class WebUiPairingRequest
{
    private readonly TaskCompletionSource<string?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal WebUiPairingRequest(string id, string code, string? remoteHost, string? label, DateTimeOffset requestedAt)
    {
        Id = id;
        Code = code;
        RemoteHost = remoteHost;
        Label = label;
        RequestedAt = requestedAt;
    }

    /// <summary>Opaque handle the browser polls with. Not a secret by itself.</summary>
    public string Id { get; }

    /// <summary>The six digits shown in both the browser and the desktop prompt.</summary>
    public string Code { get; }

    /// <summary>Address the request arrived from, for the prompt.</summary>
    public string? RemoteHost { get; }

    /// <summary>Browser and platform description, for the prompt.</summary>
    public string? Label { get; }

    public DateTimeOffset RequestedAt { get; }

    /// <summary>
    /// Resolves to the cookie token once approved, or <see langword="null"/> when
    /// denied or timed out. Never faults.
    /// </summary>
    public Task<string?> Completion => _completion.Task;

    internal void Complete(string token) => _completion.TrySetResult(token);

    /// <summary>Answers with "no". Returns false if the attempt was already answered.</summary>
    internal bool Reject() => _completion.TrySetResult(null);
}

/// <summary>A signed-in browser, as shown in settings.</summary>
public sealed record WebUiSessionInfo(
    string Label,
    string? RemoteHost,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? LastSeenAt);
