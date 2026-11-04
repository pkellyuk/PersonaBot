using Automaton.Core.Services;
using Automaton.Core.Services.Search;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

internal sealed record CliSearchPage(string Owner, string IndexPath, string Freshness, int Offset, int Limit,
    bool HasMore, IReadOnlyList<ConversationMessageHit> Hits, IReadOnlyDictionary<string, CliSearchChatLabel>? Chats = null);
internal sealed record CliSearchChatLabel(string Name, bool Archived);

/// <summary>A command owns a lexical index lease, reconciles it, reads a page, then releases it. No model or scheduler.</summary>
internal sealed class CliSearchService
{
    private readonly ConfigDatabase _source;

    internal CliSearchService(ConfigDatabase? source = null)
    {
        _source = source ?? ConfigDatabase.Instance;
    }

    internal CliSearchPage Search(string query, int offset, int limit, string? projectId, string archive, string origin,
        bool cached, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query) || query.Length > 1000 || offset is < 0 or > 1_000_000 || limit is < 1 or > 100)
            throw new ArgumentException("Invalid search query or page bounds.");
        if (archive is not ("active" or "archived" or "all") || origin is not ("all" or "raw" or "compressed"))
            throw new ArgumentException("Invalid search filter.");
        var path = SearchDatabase.PathFor(_source.DatabasePath);
        // Take ownership before opening a writable handle: even schema setup is
        // a write. Cached searches neither create nor migrate the derived file.
        using var lease = cached ? null : AcquireIndexLease(path + ".lock");
        using var index = new SearchDatabase(path, _source.DatabasePath, writable: !cached);
        if (!index.IsAvailable) throw new InvalidOperationException("The CLI search index is unavailable. Run search without --cached to build it.");
        using var search = new ConversationSearchService(index, _source);
        var freshness = "unchecked";
        if (!cached)
        {
            Reconcile(index, search, token);
            freshness = "current";
        }
        var hits = search.SearchMessagePage(query, limit + 1, offset, projectId, archive,
            origin == "all" ? null : new[] { origin });
        token.ThrowIfCancellationRequested();
        var visible = hits.Take(limit).ToList();
        return new("local", index.DatabasePath, freshness, offset, limit, hits.Count > limit, visible, Describe(visible));
    }

    internal async Task<CliSearchPage> SearchInteractiveAsync(string query, int offset, int limit, string? projectId,
        string archive, string origin, SearchIndexer? indexer, CancellationToken token)
    {
        // A host-owned worker already holds the file lease. Ask it to reconcile
        // and wait for committed revisions, never open a second writable handle.
        if (indexer == null) return await Task.Run(() => Search(query, offset, limit, projectId, archive, origin, false, token), token).ConfigureAwait(false);
        var path = SearchDatabase.PathFor(_source.DatabasePath);
        if (!string.Equals(path, indexer.DatabasePath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("The index worker belongs to another profile.");
        return await Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (!indexer.IsRunning) throw new InvalidOperationException("The index worker is stopping. Retry after it has stopped.");
            using var index = new SearchDatabase(path, _source.DatabasePath, writable: false);
            if (!index.IsAvailable) throw new InvalidOperationException("The local search index is unavailable.");
            await indexer.ReconcileAsync(token).ConfigureAwait(false);
            while (!IsCurrent(index))
            {
                token.ThrowIfCancellationRequested();
                if (!indexer.IsRunning) throw new InvalidOperationException("The index worker stopped before history was current.");
                await Task.Delay(25, token).ConfigureAwait(false);
            }
            using var search = new ConversationSearchService(index, _source);
            var hits = search.SearchMessagePage(query, limit + 1, offset, projectId, archive,
                origin == "all" ? null : new[] { origin });
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(index)) throw new InvalidOperationException("Chat history changed while searching. Refresh the page.");
            var visible = hits.Take(limit).ToList();
            return new CliSearchPage("local", path, "current", offset, limit, hits.Count > limit, visible, Describe(visible));
        }, token).ConfigureAwait(false);
    }

    private IReadOnlyDictionary<string, CliSearchChatLabel> Describe(IReadOnlyList<ConversationMessageHit> hits)
    {
        var ids = hits.Select(hit => hit.StateId).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return new Dictionary<string, CliSearchChatLabel>();
        var parameters = ids.Select((id, i) => new SqliteParameter($"@s{i}", id)).ToArray();
        const string sameState = "replace(trim(t.StateFilePath),char(92),'/')=replace(trim(cs.Id),char(92),'/') COLLATE NOCASE";
        var rows = _source.Query($"""
            SELECT cs.Id, substr(COALESCE((SELECT t.Name FROM Threads t WHERE {sameState} ORDER BY t.Id LIMIT 1),
                CASE WHEN json_valid(cs.State) THEN COALESCE(json_extract(cs.State,'$.displayName'),json_extract(cs.State,'$.DisplayName')) END,cs.Id),1,160) AS Name,
                (COALESCE(cs.IsArchived,0)<>0 OR EXISTS(SELECT 1 FROM Threads t WHERE {sameState} AND t.IsArchived<>0)) AS Archived
            FROM ConversationState cs WHERE cs.Id IN ({string.Join(",", parameters.Select(item => item.ParameterName))})
            """, parameters);
        return rows.ToDictionary(row => (string)row["Id"]!, row => new CliSearchChatLabel((string)row["Name"]!, Convert.ToInt64(row["Archived"]) != 0), StringComparer.Ordinal);
    }

    private static bool IsCurrent(SearchDatabase index) => index.ExecuteScalar<long>("""
        SELECT (SELECT COUNT(*) FROM src.ConversationState cs LEFT JOIN IndexProgress p ON p.Source='chat' AND p.Id=cs.Id
            WHERE p.FtsRevision IS NULL OR COALESCE(p.SourceRevision,-1)<>COALESCE(cs.Revision,0) OR p.SourceUpdatedAt IS NOT cs.UpdatedAt)
        + (SELECT COUNT(*) FROM IndexProgress p WHERE p.Source='chat' AND NOT EXISTS(SELECT 1 FROM src.ConversationState cs WHERE cs.Id=p.Id))
        """) == 0;

    private static FileStream AcquireIndexLease(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new InvalidOperationException("The search index has another writer. Retry after it finishes, or use --cached for explicitly unchecked results.", ex); }
    }

    private static void Reconcile(SearchDatabase index, ConversationSearchService search, CancellationToken token)
    {
        // Fetch metadata in bounded batches; only changed conversations use the
        // shared full-transcript indexer. Source revisions advance on saves.
        string after = "";
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var rows = index.Query("""
                SELECT cs.Id FROM src.ConversationState cs
                LEFT JOIN IndexProgress p ON p.Source='chat' AND p.Id=cs.Id
                WHERE cs.Id>@after AND (p.FtsRevision IS NULL OR COALESCE(p.SourceRevision,-1)<>COALESCE(cs.Revision,0) OR p.SourceUpdatedAt IS NOT cs.UpdatedAt)
                ORDER BY cs.Id LIMIT 100
                """, new SqliteParameter("@after", after));
            if (rows.Count == 0) break;
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                after = (string)row["Id"]!;
                search.IndexStoredConversation(ConversationSearchService.ChatSource, after);
            }
        }
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var removed = index.Query("""
                SELECT Id FROM IndexProgress p WHERE Source='chat'
                AND NOT EXISTS (SELECT 1 FROM src.ConversationState cs WHERE cs.Id=p.Id) LIMIT 100
                """);
            if (removed.Count == 0) break;
            foreach (var row in removed)
            {
                token.ThrowIfCancellationRequested();
                search.RemoveStateFromIndex(ConversationSearchService.ChatSource, (string)row["Id"]!);
            }
        }
        // Do not label a raced pass current. In the executable the profile lease
        // excludes other CLI writers; this also catches external source writers.
        if (index.ExecuteScalar<long>("""
            SELECT COUNT(*) FROM src.ConversationState cs LEFT JOIN IndexProgress p ON p.Source='chat' AND p.Id=cs.Id
            WHERE p.FtsRevision IS NULL OR COALESCE(p.SourceRevision,-1)<>COALESCE(cs.Revision,0) OR p.SourceUpdatedAt IS NOT cs.UpdatedAt
            """) != 0) throw new InvalidOperationException("Chat history changed during indexing. Retry the search.");
    }

}
