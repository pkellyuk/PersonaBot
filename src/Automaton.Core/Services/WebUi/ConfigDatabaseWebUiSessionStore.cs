using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services.WebUi;

/// <summary>
/// Keeps browser sessions in the <c>WebSessions</c> table of <c>config.db</c>,
/// alongside the rest of the master's state.
/// </summary>
public sealed class ConfigDatabaseWebUiSessionStore : IWebUiSessionStore
{
    private readonly ConfigDatabase _database;

    public ConfigDatabaseWebUiSessionStore(ConfigDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public void Insert(WebUiSessionRecord record)
    {
        _database.Execute(
            "INSERT OR REPLACE INTO WebSessions (TokenHash, Label, RemoteHost, CreatedAt, ExpiresAt, LastSeenAt) " +
            "VALUES (@hash, @label, @host, @created, @expires, @seen);",
            new SqliteParameter("@hash", record.TokenHash),
            new SqliteParameter("@label", record.Label),
            new SqliteParameter("@host", (object?)record.RemoteHost ?? DBNull.Value),
            new SqliteParameter("@created", Format(record.CreatedAt)),
            new SqliteParameter("@expires", Format(record.ExpiresAt)),
            new SqliteParameter("@seen", (object?)FormatOrNull(record.LastSeenAt) ?? DBNull.Value));
    }

    public WebUiSessionRecord? Find(string tokenHash)
    {
        var rows = _database.Query(
            "SELECT TokenHash, Label, RemoteHost, CreatedAt, ExpiresAt, LastSeenAt FROM WebSessions WHERE TokenHash = @hash;",
            new SqliteParameter("@hash", tokenHash));

        return rows.Count == 0 ? null : Map(rows[0]);
    }

    public void Touch(string tokenHash, DateTimeOffset seenAt)
    {
        _database.Execute(
            "UPDATE WebSessions SET LastSeenAt = @seen WHERE TokenHash = @hash;",
            new SqliteParameter("@seen", Format(seenAt)),
            new SqliteParameter("@hash", tokenHash));
    }

    public void Delete(string tokenHash)
    {
        _database.Execute(
            "DELETE FROM WebSessions WHERE TokenHash = @hash;",
            new SqliteParameter("@hash", tokenHash));
    }

    public IReadOnlyList<WebUiSessionRecord> List()
    {
        return _database
            .Query("SELECT TokenHash, Label, RemoteHost, CreatedAt, ExpiresAt, LastSeenAt FROM WebSessions ORDER BY CreatedAt DESC;")
            .Select(Map)
            .ToList();
    }

    public int DeleteAll() => _database.Execute("DELETE FROM WebSessions;");

    private static WebUiSessionRecord Map(IReadOnlyDictionary<string, object?> row) => new(
        Text(row, "TokenHash") ?? string.Empty,
        Text(row, "Label") ?? "Browser",
        Text(row, "RemoteHost"),
        Parse(row, "CreatedAt") ?? DateTimeOffset.MinValue,
        // A row with an unreadable expiry is treated as already expired rather
        // than as never expiring, so corruption cannot become a standing grant.
        Parse(row, "ExpiresAt") ?? DateTimeOffset.MinValue,
        Parse(row, "LastSeenAt"));

    private static string? Text(IReadOnlyDictionary<string, object?> row, string column) =>
        row.TryGetValue(column, out var value) ? value as string : null;

    private static DateTimeOffset? Parse(IReadOnlyDictionary<string, object?> row, string column) =>
        DateTimeOffset.TryParse(Text(row, column), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private static string Format(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static string? FormatOrNull(DateTimeOffset? value) => value is null ? null : Format(value.Value);
}
