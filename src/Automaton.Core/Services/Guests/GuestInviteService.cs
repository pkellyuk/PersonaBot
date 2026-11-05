using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Automaton.Core.Services.Guests;

/// <summary>
/// Makes, claims, checks and ends guest invites into a single chat. See GUESTS.md.
/// </summary>
/// <remarks>
/// <para>
/// The trust model is the link. Its token is 256 random bits, it is never stored -
/// only its SHA-256 is - and it can be claimed once. Claiming swaps it for a second
/// secret, the guest's cookie, also stored only as a hash. Everything a guest can
/// do afterwards is checked against that cookie and the invite it names, so ending
/// the invite ends the guest at their very next request.
/// </para>
/// <para>
/// An invite names one chat, by conversation state id, and nothing else. There is
/// no route from an invite to any other chat, the tree, settings or files.
/// </para>
/// </remarks>
public sealed class GuestInviteService
{
    /// <summary>How long an unclaimed link stays usable.</summary>
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromDays(7);

    /// <summary>How long a guest stays in once they have joined, unless revoked first (Operator, 5 Nov 2026).</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(7);

    /// <summary>Ended invites are kept this long for the owner's list, then pruned.</summary>
    public static readonly TimeSpan EndedRetention = TimeSpan.FromDays(30);

    /// <summary>A guest's LastSeenAt is written at most this often.</summary>
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    private readonly IGuestInviteStore _store;
    private readonly Func<DateTimeOffset> _clock;

    /// <summary>Raised after an invite is revoked, so open guest pages can be closed at once.</summary>
    public event EventHandler<GuestInviteRecord>? InviteRevoked;

    /// <summary>Raised after any invite is made, claimed or revoked, for the owner's lists.</summary>
    public event EventHandler<string>? InvitesChanged;

    public GuestInviteService(IGuestInviteStore store, Func<DateTimeOffset>? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Convenience overload backing invites with the master's config database.</summary>
    public GuestInviteService(ConfigDatabase database)
        : this(new ConfigDatabaseGuestInviteStore(database))
    {
    }

    /// <summary>
    /// Makes an invite into one chat.
    /// </summary>
    /// <param name="stateId">The chat's conversation state id.</param>
    /// <param name="chatName">The chat's name, shown to the guest.</param>
    /// <param name="guestName">Who it is for. Normalised; refused if nothing usable is left.</param>
    /// <param name="showHistory">Whether the guest may see the chat from before now.</param>
    /// <param name="historyAnchorId">The chat's last message id now; null for an empty chat.</param>
    /// <returns>The invite and its link token - the only copy of the token there is.</returns>
    public GuestInviteCreated Create(string stateId, string chatName, string guestName, bool showHistory, string? historyAnchorId)
    {
        AutomatonDebug.Log($"GuestInviteService.Create: Entry - stateId={stateId}, chat='{chatName}', guest='{guestName}', showHistory={showHistory}, anchor={historyAnchorId ?? "(none)"}");
        if (string.IsNullOrWhiteSpace(stateId))
        {
            throw new ArgumentException("A chat is required.", nameof(stateId));
        }

        var name = GuestMessageFormat.NormalizeName(guestName)
            ?? throw new ArgumentException("The guest needs a name.", nameof(guestName));

        var now = _clock();
        PruneEnded(now);

        // The tag carries only the name, so two guests in one chat with the same name
        // could not be told apart - not by the model, and not by their own pages.
        foreach (var existing in _store.ListForState(stateId.Trim()))
        {
            if (existing.StatusAt(now) != GuestInviteStatus.Ended
                && string.Equals(existing.GuestName, name, StringComparison.OrdinalIgnoreCase))
            {
                AutomatonDebug.Log($"GuestInviteService.Create: Exit - '{name}' already has invite {existing.Id} into {stateId}");
                throw new ArgumentException($"There is already a guest called {name} in this chat. End that invite or pick another name.", nameof(guestName));
            }
        }

        var token = CreateSecret();
        var invite = new GuestInviteRecord(
            Id: CreateId(),
            StateId: stateId.Trim(),
            ChatName: string.IsNullOrWhiteSpace(chatName) ? "Chat" : chatName.Trim(),
            GuestName: name,
            TokenHash: HashSecret(token),
            SessionHash: null,
            ShowHistory: showHistory,
            HistoryAnchorId: showHistory ? null : historyAnchorId,
            CreatedAt: now,
            ExpiresAt: now + LinkLifetime,
            ClaimedAt: null,
            ClaimedFrom: null,
            RevokedAt: null,
            LastSeenAt: null);

        _store.Insert(invite);
        AutomatonDebug.Log($"GuestInviteService.Create: Exit - invite {invite.Id} for '{name}' into {invite.StateId}, link good until {invite.ExpiresAt:O}");
        RaiseChanged(invite.StateId);
        return new GuestInviteCreated(invite, token);
    }

    /// <summary>The invite a link token names, or null. Grants nothing.</summary>
    public GuestInviteRecord? FindByLinkToken(string? token)
    {
        if (!LooksLikeSecret(token))
        {
            AutomatonDebug.Log("GuestInviteService.FindByLinkToken: not a token");
            return null;
        }

        var invite = _store.FindByTokenHash(HashSecret(token!));
        AutomatonDebug.Log($"GuestInviteService.FindByLinkToken: {(invite == null ? "no invite" : $"invite {invite.Id}, {invite.StatusAt(_clock())}")}");
        return invite;
    }

    /// <summary>
    /// Claims an invite for the browser pressing Join. Succeeds once per invite.
    /// </summary>
    /// <param name="token">The link token from the URL.</param>
    /// <param name="remoteHost">The caller's address, kept for the owner's list.</param>
    public GuestClaimResult Claim(string? token, string? remoteHost)
    {
        AutomatonDebug.Log($"GuestInviteService.Claim: Entry - from {remoteHost ?? "(unknown)"}");
        var invite = FindByLinkToken(token);
        if (invite == null)
        {
            AutomatonDebug.Log("GuestInviteService.Claim: Exit - no such invite");
            return GuestClaimResult.Refused(null, "This invite link is not valid.");
        }

        var now = _clock();
        var status = invite.StatusAt(now);
        if (status == GuestInviteStatus.Ended)
        {
            AutomatonDebug.Log($"GuestInviteService.Claim: Exit - invite {invite.Id} has ended (revoked={invite.RevokedAt is not null}, expires={invite.ExpiresAt:O})");
            return GuestClaimResult.Refused(invite, "This invite has ended.");
        }

        if (status == GuestInviteStatus.Joined)
        {
            AutomatonDebug.Log($"GuestInviteService.Claim: Exit - invite {invite.Id} was already claimed at {invite.ClaimedAt:O} from {invite.ClaimedFrom}");
            return GuestClaimResult.Refused(invite, "This invite has already been used.");
        }

        var session = CreateSecret();
        var expires = now + SessionLifetime;
        if (!_store.TryClaim(invite.Id, HashSecret(session), now, expires, remoteHost))
        {
            // Lost a race with another browser, or it was revoked a moment ago.
            AutomatonDebug.LogWarning($"GuestInviteService.Claim: Exit - invite {invite.Id} could not be claimed; another browser took it or it ended");
            return GuestClaimResult.Refused(_store.FindById(invite.Id) ?? invite, "This invite has already been used.");
        }

        var claimed = _store.FindById(invite.Id) ?? invite with
        {
            SessionHash = HashSecret(session),
            ClaimedAt = now,
            ExpiresAt = expires,
            ClaimedFrom = remoteHost,
            LastSeenAt = now,
        };

        AutomatonDebug.Log($"GuestInviteService.Claim: Exit - invite {invite.Id} claimed by {remoteHost ?? "(unknown)"} for '{invite.GuestName}', session until {expires:O}");
        RaiseChanged(invite.StateId);
        return GuestClaimResult.Claimed(claimed, session);
    }

    /// <summary>
    /// The joined invite a guest cookie belongs to, or null when the cookie is
    /// missing, unknown, revoked or expired. Every guest request goes through this.
    /// </summary>
    public GuestInviteRecord? Validate(string? sessionToken)
    {
        if (!LooksLikeSecret(sessionToken))
        {
            return null;
        }

        var invite = _store.FindBySessionHash(HashSecret(sessionToken!));
        if (invite == null)
        {
            AutomatonDebug.Log("GuestInviteService.Validate: cookie matches no invite");
            return null;
        }

        var now = _clock();
        if (invite.StatusAt(now) != GuestInviteStatus.Joined)
        {
            AutomatonDebug.Log($"GuestInviteService.Validate: invite {invite.Id} has ended (revoked={invite.RevokedAt is not null}, expires={invite.ExpiresAt:O})");
            return null;
        }

        if (invite.LastSeenAt is null || now - invite.LastSeenAt.Value >= TouchInterval)
        {
            _store.Touch(invite.Id, now);
            invite = invite with { LastSeenAt = now };
        }

        return invite;
    }

    /// <summary>The invite with this id, whatever its status. For the owner's UI.</summary>
    public GuestInviteRecord? FindById(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : _store.FindById(id.Trim());

    /// <summary>True when this invite still lets its guest in.</summary>
    public bool IsLive(string? inviteId)
    {
        var invite = FindById(inviteId);
        return invite != null && invite.StatusAt(_clock()) == GuestInviteStatus.Joined;
    }

    /// <summary>Ends an invite: the link stops working and a joined guest is put out.</summary>
    /// <returns>True when it was still standing.</returns>
    public bool Revoke(string? inviteId)
    {
        AutomatonDebug.Log($"GuestInviteService.Revoke: Entry - invite {inviteId}");
        var invite = FindById(inviteId);
        if (invite == null)
        {
            AutomatonDebug.Log($"GuestInviteService.Revoke: Exit - no invite {inviteId}");
            return false;
        }

        var now = _clock();
        if (!_store.Revoke(invite.Id, now))
        {
            AutomatonDebug.Log($"GuestInviteService.Revoke: Exit - invite {invite.Id} was already revoked");
            return false;
        }

        var revoked = invite with { RevokedAt = now };
        AutomatonDebug.Log($"GuestInviteService.Revoke: Exit - invite {invite.Id} for '{invite.GuestName}' revoked");
        try
        {
            InviteRevoked?.Invoke(this, revoked);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"GuestInviteService.Revoke: a revoke listener failed - {ex.Message}");
        }

        RaiseChanged(invite.StateId);
        return true;
    }

    /// <summary>Every invite into one chat, newest first.</summary>
    public IReadOnlyList<GuestInviteRecord> ListForChat(string? stateId) =>
        string.IsNullOrWhiteSpace(stateId) ? Array.Empty<GuestInviteRecord>() : _store.ListForState(stateId.Trim());

    /// <summary>The time now, by this service's clock.</summary>
    public DateTimeOffset Now => _clock();

    /// <summary>
    /// The link to hand the guest.
    /// </summary>
    /// <param name="baseAddress">The public address guests reach, e.g. <c>https://relay.example.com</c>.</param>
    /// <param name="token">The link token from <see cref="Create"/>.</param>
    public static string BuildLink(string baseAddress, string token)
    {
        if (string.IsNullOrWhiteSpace(baseAddress))
        {
            throw new ArgumentException("An address is required.", nameof(baseAddress));
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ArgumentException("A token is required.", nameof(token));
        }

        return baseAddress.Trim().TrimEnd('/') + "/guest/i/" + token;
    }

    /// <summary>
    /// The address guest links start with: the configured one, else this machine's
    /// own name and port.
    /// </summary>
    public static string ResolveLinkBase(string? configured, string machineName, int port)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var trimmed = configured.Trim().TrimEnd('/');
            if (!trimmed.Contains("://", StringComparison.Ordinal))
            {
                trimmed = "https://" + trimmed;
            }

            return trimmed;
        }

        var host = string.IsNullOrWhiteSpace(machineName) ? "localhost" : machineName.Trim();
        return port == 443 ? $"https://{host}" : $"https://{host}:{port}";
    }

    /// <summary>SHA-256 of a secret, as lowercase hex.</summary>
    public static string HashSecret(string secret)
    {
        if (secret == null)
        {
            throw new ArgumentNullException(nameof(secret));
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();
    }

    private void PruneEnded(DateTimeOffset now)
    {
        try
        {
            var removed = _store.DeleteEndedBefore(now - EndedRetention);
            if (removed > 0)
            {
                AutomatonDebug.Log($"GuestInviteService.PruneEnded: removed {removed} invite(s) that ended more than {EndedRetention.TotalDays:0} days ago");
            }
        }
        catch (Exception ex)
        {
            // Pruning is housekeeping; a failure must not stop an invite being made.
            AutomatonDebug.LogWarning($"GuestInviteService.PruneEnded: {ex.Message}");
        }
    }

    private void RaiseChanged(string stateId)
    {
        try
        {
            InvitesChanged?.Invoke(this, stateId);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"GuestInviteService.RaiseChanged: a listener failed - {ex.Message}");
        }
    }

    /// <summary>256 random bits, URL-safe base64 with no padding: 43 characters.</summary>
    private static string CreateSecret()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string CreateId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    /// <summary>Cheap shape check before hashing, so junk never reaches the database.</summary>
    private static bool LooksLikeSecret(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 43)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
