using System;
using System.Collections.Generic;

namespace Automaton.Core.Services.WebUi;

/// <summary>
/// Where approved browser sessions are kept.
/// </summary>
/// <remarks>
/// A seam, not an abstraction for its own sake: <see cref="WebUiSessionService"/>
/// decides who gets in, and that logic has to be testable without a real
/// <c>config.db</c> in the user's home directory.
/// </remarks>
public interface IWebUiSessionStore
{
    void Insert(WebUiSessionRecord record);

    /// <summary>The stored session for a token hash, or <see langword="null"/>.</summary>
    WebUiSessionRecord? Find(string tokenHash);

    void Touch(string tokenHash, DateTimeOffset seenAt);

    void Delete(string tokenHash);

    /// <summary>Every stored session, newest first.</summary>
    IReadOnlyList<WebUiSessionRecord> List();

    /// <summary>Deletes every session and returns how many went.</summary>
    int DeleteAll();
}

/// <summary>One stored browser session. <paramref name="TokenHash"/> is the key.</summary>
public sealed record WebUiSessionRecord(
    string TokenHash,
    string Label,
    string? RemoteHost,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? LastSeenAt);
