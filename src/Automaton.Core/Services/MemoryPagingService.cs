using Automaton.Core.Models;
using Automaton.Core.Services.Search;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services;

/// <summary>Read-only, bounded keyword/history access for the optional remember paging extension.</summary>
public sealed class MemoryPagingService(ConfigDatabase database)
{
    public async Task<MemorySearchPageResponse> SearchAsync(string query, MemorySearchPageRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Version != 1) throw new ArgumentException("Unsupported memory paging version.");
        var response = new MemorySearchPageResponse { Request = request, Query = query, SupportsSearch = true, SupportsHistory = true };
        if (request.Probe) return response;
        if (string.IsNullOrWhiteSpace(query) || query.Length > 1000 || request.Limit is < 1 or > 100 || request.Offset is < 0 or > 1_000_000)
            throw new ArgumentException("Invalid search query or page bounds.");
        if (request.Archive is not ("active" or "archived" or "all") || request.Origin is not ("raw" or "compressed" or "all"))
            throw new ArgumentException("Invalid search filter.");
        var project = ResolveProject(request.Project);
        var path = SearchDatabase.PathFor(database.DatabasePath);
        using var index = new SearchDatabase(path, database.DatabasePath, writable: false);
        if (!index.IsAvailable) throw new InvalidOperationException("The owning host has no search index. Start its indexer first.");
        var worker = SearchIndexer.Current;
        if (worker != null && !string.Equals(worker.DatabasePath, path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) worker = null;
        if (worker?.IsRunning == true) await worker.ReconcileAsync(token).ConfigureAwait(false);
        while (!IsCurrent(index))
        {
            token.ThrowIfCancellationRequested();
            if (worker?.IsRunning != true) throw new InvalidOperationException("The owning host's index is stale and has no running writer. Refresh it on that host first.");
            await Task.Delay(25, token).ConfigureAwait(false);
        }
        using var search = new ConversationSearchService(index, database);
        var hits = search.SearchMessagePage(query, request.Limit + 1, request.Offset, project, request.Archive,
            request.Origin == "all" ? null : new[] { request.Origin });
        token.ThrowIfCancellationRequested();
        if (!IsCurrent(index)) throw new InvalidOperationException("The owning chat history changed while searching. Retry the page.");
        response.HasMore = hits.Count > request.Limit;
        response.Freshness = "current";
        response.Hits = hits.Take(request.Limit).Select(hit => new RememberSearchHitBody
        {
            ConversationId = hit.ConversationId, StateId = hit.StateId, MessageId = hit.MessageId,
            MessageIndex = hit.MessageIndex, ProjectId = hit.ProjectId, Role = hit.Role, Timestamp = hit.Timestamp,
            Rank = hit.Rank, Origin = hit.Origin, MarkedSnippet = hit.MarkedSnippet, Snippet = hit.MarkedSnippet,
            Importance = hit.Importance, Source = "chat", MatchKind = "keyword"
        }).ToList();
        response.Chats = Describe(response.Hits.Select(hit => hit.StateId!));
        if (response.Hits.Any(hit => string.IsNullOrWhiteSpace(hit.StateId) || hit.StateId.Length > 4096 ||
            hit.MessageId?.Length > 4096 || hit.ConversationId.Length > 4096 || hit.Role.Length > 64 || hit.ProjectId?.Length > 4096 || hit.Timestamp?.Length > 128))
            throw new InvalidOperationException("Stored search metadata exceeds the paging contract.");
        return response;
    }

    public MemoryHistoryPageResponse History(MemoryHistoryPageRequest request, CancellationToken token)
    {
        if (request.Version != 1) throw new ArgumentException("Unsupported memory paging version.");
        if (request.Limit is < 1 or > 100 || request.MaxChars is < 1 or > 16000 || (long)request.Limit * request.MaxChars > 256000 || request.MessageId?.Length > 4096)
            throw new ArgumentException("History pages allow 1–100 rows, 1–16000 characters per body and at most 256000 body characters per page.");
        var page = new BoundedConversationHistoryReader(database).Read(request.StateId, request.Chapters, request.Offset,
            request.Limit, request.MessageId, request.ContentOffset, request.MaxChars, token);
        if (page.Messages.Any(item => string.IsNullOrWhiteSpace(item.MessageId) || item.MessageId.Length > 4096 || item.Role.Length > 64))
            throw new InvalidOperationException("Stored history metadata exceeds the paging contract.");
        return new() { Request = request, Data = page };
    }

    private string? ResolveProject(string? value)
    {
        if (value == null) return null;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096) throw new ArgumentException("Invalid project id/name.");
        var exact = database.Query("SELECT Id FROM Projects WHERE Id=@value", new SqliteParameter("@value", value));
        if (exact.Count == 1) return (string)exact[0]["Id"]!;
        var named = database.Query("SELECT Id FROM Projects WHERE Name=@value COLLATE NOCASE LIMIT 2", new SqliteParameter("@value", value));
        if (named.Count != 1) throw new ArgumentException("Project name is missing or ambiguous on the owning host. Use its exact project id.");
        return (string)named[0]["Id"]!;
    }

    private Dictionary<string, MemorySearchChatLabel> Describe(IEnumerable<string> stateIds)
    {
        var ids = stateIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return new(StringComparer.Ordinal);
        var parameters = ids.Select((id, i) => new SqliteParameter($"@s{i}", id)).ToArray();
        const string sameState = "replace(trim(t.StateFilePath),char(92),'/')=replace(trim(cs.Id),char(92),'/') COLLATE NOCASE";
        return database.Query($"""
            SELECT cs.Id, substr(COALESCE((SELECT t.Name FROM Threads t WHERE {sameState} ORDER BY t.Id LIMIT 1),
                CASE WHEN json_valid(cs.State) THEN COALESCE(json_extract(cs.State,'$.displayName'),json_extract(cs.State,'$.DisplayName')) END,cs.Id),1,160) AS Name,
                (COALESCE(cs.IsArchived,0)<>0 OR EXISTS(SELECT 1 FROM Threads t WHERE {sameState} AND t.IsArchived<>0)) AS Archived
            FROM ConversationState cs WHERE cs.Id IN ({string.Join(",", parameters.Select(item => item.ParameterName))})
            """, parameters).ToDictionary(row => (string)row["Id"]!, row => new MemorySearchChatLabel((string)row["Name"]!, Convert.ToInt64(row["Archived"]) != 0), StringComparer.Ordinal);
    }

    private static bool IsCurrent(SearchDatabase index) => index.ExecuteScalar<long>("""
        SELECT (SELECT COUNT(*) FROM src.ConversationState cs LEFT JOIN IndexProgress p ON p.Source='chat' AND p.Id=cs.Id
            WHERE p.FtsRevision IS NULL OR COALESCE(p.SourceRevision,-1)<>COALESCE(cs.Revision,0) OR p.SourceUpdatedAt IS NOT cs.UpdatedAt)
        + (SELECT COUNT(*) FROM IndexProgress p WHERE p.Source='chat' AND NOT EXISTS(SELECT 1 FROM src.ConversationState cs WHERE cs.Id=p.Id))
        """) == 0;
}
