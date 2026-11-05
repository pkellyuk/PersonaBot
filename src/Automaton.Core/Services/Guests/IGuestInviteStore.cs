using System;
using System.Collections.Generic;

namespace Automaton.Core.Services.Guests;

/// <summary>
/// Where guest invites are kept. A seam so <see cref="GuestInviteService"/>, which
/// decides who gets into a chat, can be tested without a real <c>config.db</c>.
/// </summary>
public interface IGuestInviteStore
{
    void Insert(GuestInviteRecord record);

    GuestInviteRecord? FindById(string id);

    GuestInviteRecord? FindByTokenHash(string tokenHash);

    GuestInviteRecord? FindBySessionHash(string sessionHash);

    /// <summary>
    /// Claims an invite for one browser. Must succeed for at most one caller per
    /// invite however many race for it: true only when the invite was unclaimed,
    /// unrevoked and unexpired at <paramref name="claimedAt"/> and is now claimed.
    /// </summary>
    bool TryClaim(string id, string sessionHash, DateTimeOffset claimedAt, DateTimeOffset expiresAt, string? claimedFrom);

    /// <summary>Ends an invite. True when it was still standing.</summary>
    bool Revoke(string id, DateTimeOffset revokedAt);

    void Touch(string id, DateTimeOffset seenAt);

    /// <summary>Every invite into one chat, newest first.</summary>
    IReadOnlyList<GuestInviteRecord> ListForState(string stateId);

    /// <summary>Every invite, newest first.</summary>
    IReadOnlyList<GuestInviteRecord> ListAll();

    /// <summary>Deletes invites that ended (revoked or expired) before <paramref name="cutoff"/>; returns how many went.</summary>
    int DeleteEndedBefore(DateTimeOffset cutoff);
}
