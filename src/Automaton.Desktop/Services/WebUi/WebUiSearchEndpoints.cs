using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.Core.Services.Search;
using Microsoft.AspNetCore.Http;

namespace Automaton.Desktop.Services.WebUi;

/// <summary>
/// Searching every past conversation from the browser.
/// </summary>
/// <remarks>
/// <para>
/// This is the desktop's Ctrl+Shift+F served over HTTP: the same transcript
/// index, the same switches (keyword hits from messages as sent, from compaction
/// summaries, and hits found by meaning), and the same grouping of hits under the
/// conversation they came from. The browser is the operator's own view of the
/// master, so there is nothing to scope - it sees what the desktop dialog sees.
/// </para>
/// <para>
/// Called on every keystroke, so it is a GET with no side effects at all: no
/// audit row, no touch of the conversation, nothing that turns typing into
/// history. Snippets travel as marked and unmarked runs rather than as markup,
/// so nothing anybody typed into a chat is ever handed to innerHTML.
/// </para>
/// <para>
/// Route: <c>GET /webui/search?q=&amp;raw=1&amp;compressed=1&amp;semantic=1&amp;max=</c>.
/// </para>
/// </remarks>
public static class WebUiSearchEndpoints
{
    /// <summary>Below this the index answers with everything, which is noise.</summary>
    public const int MinimumQueryLength = 2;

    /// <summary>Message hits read per search before they are grouped. Matches the desktop dialog.</summary>
    private const int DefaultMaxHits = 500;

    /// <summary>Quoted lines shown under one conversation.</summary>
    private const int SnippetsPerChat = 3;

    public static async Task HandleAsync(HttpContext context, WebUiFeatures features)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(features);

        var query = context.Request.Query["q"].ToString().Trim();
        AutomatonDebug.Log($"WebUiSearchEndpoints.HandleAsync: Entry - query='{query}'");

        if (!HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var search = features.Search?.Invoke();
        if (search == null || !search.IsAvailable)
        {
            AutomatonDebug.Log("WebUiSearchEndpoints.HandleAsync: Exit - search is unavailable on this master");
            await WriteJsonAsync(context, new { chats = Array.Empty<object>(), available = false, semanticAvailable = false });
            return;
        }

        if (query.Length < MinimumQueryLength)
        {
            AutomatonDebug.Log("WebUiSearchEndpoints.HandleAsync: Exit - query too short");
            await WriteJsonAsync(context, new { chats = Array.Empty<object>(), available = true, semanticAvailable = search.SemanticAvailable });
            return;
        }

        var includeRaw = ReadSwitch(context, "raw", true);
        var includeCompressed = ReadSwitch(context, "compressed", true);
        var semantic = ReadSwitch(context, "semantic", true) && search.SemanticAvailable;
        var maxHits = ReadInt(context, "max", DefaultMaxHits, 1, 2000);

        var origins = new List<string>(2);
        if (includeRaw)
        {
            origins.Add(SearchOrigins.Raw);
        }

        if (includeCompressed)
        {
            origins.Add(SearchOrigins.Compressed);
        }

        List<ConversationMessageHit> hits;
        try
        {
            hits = await search.SearchMessagesAsync(
                query,
                maxHits,
                projectId: null,
                semantic,
                context.RequestAborted,
                origins);
        }
        catch (OperationCanceledException)
        {
            // The browser typed on and abandoned this one.
            AutomatonDebug.Log("WebUiSearchEndpoints.HandleAsync: Exit - request aborted");
            return;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WebUiSearchEndpoints.HandleAsync: search failed for '{query}': {ex.Message}");
            await WriteJsonAsync(context, new { chats = Array.Empty<object>(), available = true, semanticAvailable = search.SemanticAvailable, error = "Search failed." });
            return;
        }

        var chats = Group(hits, features.Summaries ?? ConversationHistoryReader.LoadSummaries);

        AutomatonDebug.Log(
            $"WebUiSearchEndpoints.HandleAsync: Exit - '{query}' raw={includeRaw} compressed={includeCompressed} semantic={semantic}: {hits.Count} hit(s) in {chats.Count} chat(s)");

        await WriteJsonAsync(context, new
        {
            chats,
            available = true,
            semanticAvailable = search.SemanticAvailable,
        });
    }

    /// <summary>
    /// Hits under the conversation they came from, in the order the index ranked
    /// them - the first hit for a conversation fixes that conversation's place.
    /// </summary>
    /// <remarks>
    /// Public and pure so the grouping can be tested without an index: it takes
    /// the hits and a way of naming the conversations they belong to.
    /// </remarks>
    public static List<object> Group(
        IReadOnlyList<ConversationMessageHit> hits,
        Func<IReadOnlyCollection<string>, Dictionary<string, ConversationSummary>> summaries)
    {
        ArgumentNullException.ThrowIfNull(hits);
        ArgumentNullException.ThrowIfNull(summaries);

        if (hits.Count == 0)
        {
            return [];
        }

        var sessionIds = hits
            .Select(hit => hit.ConversationId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Dictionary<string, ConversationSummary> named;
        try
        {
            named = summaries(sessionIds);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"WebUiSearchEndpoints.Group: could not name {sessionIds.Count} conversation(s): {ex.Message}");
            named = new Dictionary<string, ConversationSummary>(StringComparer.Ordinal);
        }

        var order = new List<string>();
        var byChat = new Dictionary<string, List<ConversationMessageHit>>(StringComparer.Ordinal);
        foreach (var hit in hits)
        {
            if (string.IsNullOrWhiteSpace(hit.ConversationId))
            {
                continue;
            }

            if (!byChat.TryGetValue(hit.ConversationId, out var list))
            {
                list = [];
                byChat[hit.ConversationId] = list;
                order.Add(hit.ConversationId);
            }

            list.Add(hit);
        }

        var chats = new List<object>(order.Count);
        foreach (var sessionId in order)
        {
            var group = byChat[sessionId];
            named.TryGetValue(sessionId, out var summary);

            // The state id is the key a chat is opened by. A hit carries the row
            // it came from; the summary carries the row that holds the real
            // conversation when a SessionId maps to more than one.
            var stateId = summary?.StateId;
            if (string.IsNullOrWhiteSpace(stateId))
            {
                stateId = group.Select(hit => hit.StateId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            }

            var title = summary?.Title;
            if (string.IsNullOrWhiteSpace(title))
            {
                title = "Untitled chat";
            }

            chats.Add(new
            {
                id = stateId ?? string.Empty,
                sessionId,
                title,
                project = summary?.ProjectName,
                archived = summary?.IsArchived ?? false,
                lastActive = summary?.UpdatedAt,
                matches = group.Count,
                importance = group.Max(hit => hit.Importance),
                snippets = group.Take(SnippetsPerChat).Select(DescribeSnippet).ToList(),
            });
        }

        return chats;
    }

    private static object DescribeSnippet(ConversationMessageHit hit) => new
    {
        role = string.Equals(hit.Role, "user", StringComparison.OrdinalIgnoreCase) ? "user" : "assistant",
        kind = hit.MatchKind,
        origin = hit.Origin,
        parts = SplitMarked(hit.MarkedSnippet),
    };

    /// <summary>
    /// A marked snippet as alternating runs: <c>{t, m}</c> where <c>m</c> says
    /// whether the run was a matched term. The markers never reach the page.
    /// </summary>
    public static List<object> SplitMarked(string? marked)
    {
        var parts = new List<object>();
        if (string.IsNullOrEmpty(marked))
        {
            return parts;
        }

        var start = ConversationSearchService.HighlightStart[0];
        var end = ConversationSearchService.HighlightEnd[0];
        var buffer = new System.Text.StringBuilder();
        var inMatch = false;

        void Flush()
        {
            if (buffer.Length == 0)
            {
                return;
            }

            parts.Add(new { t = buffer.ToString(), m = inMatch });
            buffer.Clear();
        }

        foreach (var ch in marked)
        {
            if (ch == start)
            {
                Flush();
                inMatch = true;
                continue;
            }

            if (ch == end)
            {
                Flush();
                inMatch = false;
                continue;
            }

            buffer.Append(ch);
        }

        Flush();
        return parts;
    }

    private static bool ReadSwitch(HttpContext context, string name, bool fallback)
    {
        var value = context.Request.Query[name].ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        return value is "1" or "true" or "on" or "yes";
    }

    private static int ReadInt(HttpContext context, string name, int fallback, int min, int max)
    {
        var value = context.Request.Query[name].ToString();
        if (!int.TryParse(value, out var parsed))
        {
            return fallback;
        }

        return Math.Clamp(parsed, min, max);
    }

    private static async Task WriteJsonAsync(HttpContext context, object payload)
    {
        context.Response.ContentType = "application/json; charset=utf-8";

        // Nothing about a search is worth keeping in a cache: the answer changes
        // with the next thing said, and the query is in the URL.
        context.Response.Headers.CacheControl = "no-store";

        await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
}
