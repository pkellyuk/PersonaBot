using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services.Guests;

/// <summary>
/// Keeps guest invites in the <c>GuestInvites</c> table of <c>config.db</c>, beside
/// the WebUI's own browser sessions.
/// </summary>
/// <remarks>
/// Times are stored as UTC round-trip strings. Those sort and compare as text in
/// time order, which is what lets <see cref="TryClaim"/> test the expiry inside
/// its single conditional UPDATE.
/// </remarks>
public sealed class ConfigDatabaseGuestInviteStore : IGuestInviteStore
{
    private const string Columns =
        "Id, StateId, ChatName, GuestName, TokenHash, SessionHash, ShowHistory, HistoryAnchorId, " +
        "CreatedAt, ExpiresAt, ClaimedAt, ClaimedFrom, RevokedAt, LastSeenAt";

    private readonly ConfigDatabase _database;

    public ConfigDatabaseGuestInviteStore(ConfigDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public void Insert(GuestInviteRecord record)
    {
        if (record == null)
        {
            throw new ArgumentNullException(nameof(record));
        }

        _database.Execute(
            $"INSERT INTO GuestInvites ({Columns}) VALUES " +
            "(@id, @state, @chat, @guest, @token, @session, @history, @anchor, @created, @expires, @claimed, @from, @revoked, @seen);",
            new SqliteParameter("@id", record.Id),
            new SqliteParameter("@state", record.StateId),
            new SqliteParameter("@chat", record.ChatName),
            new SqliteParameter("@guest", record.GuestName),
            new SqliteParameter("@token", record.TokenHash),
            new SqliteParameter("@session", (object?)record.SessionHash ?? DBNull.Value),
            new SqliteParameter("@history", record.ShowHistory ? 1 : 0),
            new SqliteParameter("@anchor", (object?)record.HistoryAnchorId ?? DBNull.Value),
            new SqliteParameter("@created", Format(record.CreatedAt)),
            new SqliteParameter("@expires", Format(record.ExpiresAt)),
            new SqliteParameter("@claimed", (object?)FormatOrNull(record.ClaimedAt) ?? DBNull.Value),
            new SqliteParameter("@from", (object?)record.ClaimedFrom ?? DBNull.Value),
            new SqliteParameter("@revoked", (object?)FormatOrNull(record.RevokedAt) ?? DBNull.Value),
            new SqliteParameter("@seen", (object?)FormatOrNull(record.LastSeenAt) ?? DBNull.Value));
    }

    public GuestInviteRecord? FindById(string id) => FindOne("Id", id);

    public GuestInviteRecord? FindByTokenHash(string tokenHash) => FindOne("TokenHash", tokenHash);

    public GuestInviteRecord? FindBySessionHash(string sessionHash) => FindOne("SessionHash", sessionHash);

    public bool TryClaim(string id, string sessionHash, DateTimeOffset claimedAt, DateTimeOffset expiresAt, string? claimedFrom)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(sessionHash))
        {
            return false;
        }

        // One statement, so two browsers pressing Join at once cannot both pass the
        // "not yet claimed" test: SQLite runs it under one write lock.
        var changed = _database.Execute(
            "UPDATE GuestInvites SET SessionHash = @session, ClaimedAt = @claimed, ExpiresAt = @expires, " +
            "ClaimedFrom = @from, LastSeenAt = @claimed " +
            "WHERE Id = @id AND ClaimedAt IS NULL AND RevokedAt IS NULL AND ExpiresAt > @claimed;",
            new SqliteParameter("@session", sessionHash),
            new SqliteParameter("@claimed", Format(claimedAt)),
            new SqliteParameter("@expires", Format(expiresAt)),
            new SqliteParameter("@from", (object?)claimedFrom ?? DBNull.Value),
            new SqliteParameter("@id", id));

        return changed == 1;
    }

    public bool Revoke(string id, DateTimeOffset revokedAt)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var changed = _database.Execute(
            "UPDATE GuestInvites SET RevokedAt = @revoked WHERE Id = @id AND RevokedAt IS NULL;",
            new SqliteParameter("@revoked", Format(revokedAt)),
            new SqliteParameter("@id", id));

        return changed == 1;
    }

    public void Touch(string id, DateTimeOffset seenAt)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        _database.Execute(
            "UPDATE GuestInvites SET LastSeenAt = @seen WHERE Id = @id;",
            new SqliteParameter("@seen", Format(seenAt)),
            new SqliteParameter("@id", id));
    }

    public IReadOnlyList<GuestInviteRecord> ListForState(string stateId)
    {
        if (string.IsNullOrWhiteSpace(stateId))
        {
            return Array.Empty<GuestInviteRecord>();
        }

        return _database
            .Query($"SELECT {Columns} FROM GuestInvites WHERE StateId = @state ORDER BY CreatedAt DESC;",
                new SqliteParameter("@state", stateId))
            .Select(Map)
            .ToList();
    }

    public IReadOnlyList<GuestInviteRecord> ListAll()
    {
        return _database
            .Query($"SELECT {Columns} FROM GuestInvites ORDER BY CreatedAt DESC;")
            .Select(Map)
            .ToList();
    }

    public int DeleteEndedBefore(DateTimeOffset cutoff)
    {
        return _database.Execute(
            "DELETE FROM GuestInvites WHERE (RevokedAt IS NOT NULL AND RevokedAt < @cutoff) OR ExpiresAt < @cutoff;",
            new SqliteParameter("@cutoff", Format(cutoff)));
    }

    private GuestInviteRecord? FindOne(string column, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var rows = _database.Query(
            $"SELECT {Columns} FROM GuestInvites WHERE {column} = @value LIMIT 1;",
            new SqliteParameter("@value", value));

        return rows.Count == 0 ? null : Map(rows[0]);
    }

    private static GuestInviteRecord Map(IReadOnlyDictionary<string, object?> row) => new(
        Text(row, "Id") ?? string.Empty,
        Text(row, "StateId") ?? string.Empty,
        Text(row, "ChatName") ?? string.Empty,
        Text(row, "GuestName") ?? "Guest",
        Text(row, "TokenHash") ?? string.Empty,
        Text(row, "SessionHash"),
        Number(row, "ShowHistory") == 1,
        Text(row, "HistoryAnchorId"),
        Parse(row, "CreatedAt") ?? DateTimeOffset.MinValue,
        // An unreadable expiry counts as already past, so a damaged row can never
        // become an invite that lasts forever.
        Parse(row, "ExpiresAt") ?? DateTimeOffset.MinValue,
        Parse(row, "ClaimedAt"),
        Text(row, "ClaimedFrom"),
        Parse(row, "RevokedAt"),
        Parse(row, "LastSeenAt"));

    private static string? Text(IReadOnlyDictionary<string, object?> row, string column) =>
        row.TryGetValue(column, out var value) ? value as string : null;

    private static long Number(IReadOnlyDictionary<string, object?> row, string column) =>
        row.TryGetValue(column, out var value) && value is not null
            ? Convert.ToInt64(value, CultureInfo.InvariantCulture)
            : 0;

    private static DateTimeOffset? Parse(IReadOnlyDictionary<string, object?> row, string column) =>
        DateTimeOffset.TryParse(Text(row, column), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    /// <summary>UTC always, so stored times compare correctly as text.</summary>
    private static string Format(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static string? FormatOrNull(DateTimeOffset? value) => value is null ? null : Format(value.Value);
}
