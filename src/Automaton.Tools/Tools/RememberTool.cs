using Automaton.Core.Services.Goals;
using System.Text;
using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Search;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

/// <summary>
/// Tool for searching past conversation history using full-text search.
/// Allows the LLM to recall information from previous conversations.
/// </summary>
public class RememberTool : BaseTool<RememberToolParameters>
{
    public override string Id => "remember";

    public override string Description => "Search past conversation history, both by keyword and by meaning. " +
        "Keyword search takes FTS5 syntax; alongside it, a plain-English description of what was discussed " +
        "will find the conversation even when it uses none of the same words. Each result says how it matched, " +
        "so a snippet containing none of your search terms is a genuine match by meaning rather than a mistake. " +
        "Use this when the user asks about something discussed in a previous session, or when historical " +
        "context might help answer a question.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["query"] = Property("string", 
                "The search query. Supports FTS5 syntax: " +
                "AND/OR/NOT operators, quoted phrases for exact matching, " +
                "asterisk* for prefix matching. Examples: " +
                "\"sqlite fts\" matches exact phrase; " +
                "sqlite AND fts matches both; " +
                "config* matches config, configuration, etc."),
            ["maxResults"] = new JsonSchemaProperty
            {
                Type = "integer",
                Description = "Optional maximum number of results to return. Defaults to 10.",
                Minimum = 1,
                Maximum = 50
            },
            ["source"] = Property("string",
                "Which conversation pool to search: 'chats' (default — raw chat history), " +
                "'dreams' (curated dream mirrors only), or 'both'. Each result is tagged [chat] or [dream].",
                new List<string> { "chats", "dreams", "both" }),
            ["goalId"] = Property("string",
                "Optional. Only search the conversations that worked on this project goal, and the decisions recorded on it. " +
                "Use it to pick a goal back up: what was tried, what was decided and why."),
            ["deviceId"] = Property("string",
                "Optional. Remote Automaton peer to search instead of the local index. " +
                "Accepts either the device ID (GUID) or the device name (e.g. 'desktop-demo'). " +
                "When set, the query is forwarded to that device's local memory and its results are returned. " +
                "Use this to recall things known by another machine on your network.")
        },
        new List<string> { "query" });

    protected override async Task<ToolResult> ExecuteInternalAsync(RememberToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        AutomatonDebug.Log($"RememberTool.ExecuteInternalAsync: Entry - query={parameters.Query?.Substring(0, Math.Min(50, parameters.Query?.Length ?? 0))}..., source={parameters.Source ?? "chats"}, deviceId={parameters.DeviceId ?? "<local>"}");
        if (string.IsNullOrWhiteSpace(parameters.Query))
        {
            throw new ArgumentException("query is required and cannot be empty");
        }

        var searchService = ConversationSearchService.Instance;
        var maxResults = parameters.MaxResults ?? 10;
        var source = ParseSearchSource(parameters.Source);

        // Use ProjectPath instead of ProjectId because the FTS index stores the working directory path,
        // not the project UUID. This matches how ConversationPersistenceService stores conversations.
        var projectFilter = context.ProjectPath ?? context.ProjectId;

        List<ConversationSearchResult> results;
        var omittedCurrent = 0;
        var decisions = new List<GoalJournalHit>();
        int totalIndexed;
        int totalConversations;
        string? remoteDeviceId = string.IsNullOrWhiteSpace(parameters.DeviceId) ? null : parameters.DeviceId!.Trim();

        if (remoteDeviceId != null)
        {
            var rpc = RemoteSessionService.Current;
            if (rpc == null)
            {
                throw new InvalidOperationException("Remote search requested but no RemoteSessionService is active on this device.");
            }

            AutomatonDebug.Log($"RememberTool: Remote search - target='{remoteDeviceId}', query='{parameters.Query}', maxResults={maxResults}, source={source}");

            // Remote scope intentionally ignores the local project filter — projects are
            // local to each device's tree and won't match cross-device.
            var remoteWatch = System.Diagnostics.Stopwatch.StartNew();
            var response = await rpc.SearchRemoteMemoryAsync(
                remoteDeviceId,
                parameters.Query!,
                maxResults,
                parameters.Source ?? "chats",
                projectFilter: null,
                global: false,
                cancellationToken: context.CancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(response.Error))
            {
                throw new InvalidOperationException($"Remote device returned error: {response.Error}");
            }

            results = response.Hits.Select(h => new ConversationSearchResult
            {
                ConversationId = h.ConversationId,
                SessionId = h.ConversationId,
                ProjectId = h.ProjectId,
                Role = h.Role,
                Snippet = h.Snippet,
                Rank = h.Rank,
                Source = h.Source,
                Timestamp = h.Timestamp,
                Origin = SearchOrigins.Normalize(h.Origin)
            }).ToList();
            totalIndexed = response.TotalMessagesIndexed;
            totalConversations = response.IndexedConversations;

            AutomatonDebug.Log($"RememberTool: Remote search returned {results.Count} results");
            AutomatonDebug.Log(
                $"[RememberTiming] remote search to '{remoteDeviceId}' took {remoteWatch.ElapsedMilliseconds}ms, " +
                $"thread #{System.Threading.Thread.CurrentThread.ManagedThreadId}" +
                $"{(System.Threading.Thread.CurrentThread.IsThreadPoolThread ? " (pool)" : " (NOT pool)")}");
        }
        else
        {
            // DEBUG: Log the search parameters
            AutomatonDebug.Log($"RememberTool: Search - query='{parameters.Query}', maxResults={maxResults}, projectFilter='{projectFilter ?? "null"}', source={source}");

            // Perform the search with project filter (can be null for workspace-level chat).
            // Timed separately from the counts that follow: the search shares a lock
            // with the FTS indexer, so a fast query can still wait a long time to
            // start, and only the split tells the two apart.
            var searchWatch = System.Diagnostics.Stopwatch.StartNew();
            // A few more than asked for, so leaving out the current conversation does not
            // leave the model short of the count it wanted.
            var goalFilter = GoalMemory.Resolve(parameters.GoalId, context, global: false);
            if (goalFilter.NotFound)
            {
                // The goal is not in this chat's project, or does not exist. No search is run.
                return new ToolResult { Title = "Goal not found", Output = $"Goal not found: {parameters.GoalId}. No search was run." };
            }

            results = await searchService.SearchAsync(parameters.Query!, goalFilter.Active ? GoalMemory.GoalOverFetch : maxResults + OverFetch, projectFilter, source, cancellationToken: context.CancellationToken);
            results = goalFilter.Apply(results);
            results = OmitCurrentConversation(results, context.SessionId, out omittedCurrent);
            results = results.Take(maxResults).ToList();
            decisions = GoalMemory.Decisions(context.ProjectId, parameters.Query!, goalFilter, global: false);
            searchWatch.Stop();

            var countsWatch = System.Diagnostics.Stopwatch.StartNew();
            totalIndexed = searchService.GetTotalMessagesIndexed();
            totalConversations = searchService.GetIndexedCount();
            countsWatch.Stop();

            AutomatonDebug.Log(
                $"[RememberTiming] local search took {searchWatch.ElapsedMilliseconds}ms, " +
                $"index counts took {countsWatch.ElapsedMilliseconds}ms, " +
                $"thread #{System.Threading.Thread.CurrentThread.ManagedThreadId}" +
                $"{(System.Threading.Thread.CurrentThread.IsThreadPoolThread ? " (pool)" : " (NOT pool)")}");
        }
        
        // DEBUG: Log the result count
        AutomatonDebug.Log($"RememberTool: Search returned {results.Count} results");

        // Format the results
        var output = new StringBuilder();
        
        if (results.Count == 0)
        {
            output.AppendLine(remoteDeviceId == null
                ? "No matching conversations found."
                : $"No matching conversations found on device '{remoteDeviceId}'.");
            output.AppendLine();
            output.AppendLine("Tips:");
            output.AppendLine("• Try simpler search terms");
            output.AppendLine("• Use quotes for exact phrase matching: \"exact phrase\"");
            output.AppendLine("• Use asterisk for prefix matching: config*");
            if (remoteDeviceId == null)
            {
                output.AppendLine("• Check if you're in a project-specific thread (results are filtered to current project)");
            }
        }
        else
        {
            output.AppendLine(remoteDeviceId == null
                ? $"Found {results.Count} matching conversation(s):"
                : $"Found {results.Count} matching conversation(s) on device '{remoteDeviceId}':");
            output.AppendLine();
            AppendOriginLegend(output, results);
            AppendCurrentConversationNote(output, omittedCurrent);
            results = OmitIrrelevant(results, output);

            for (int i = 0; i < results.Count; i++)
            {
                var result = results[i];
                output.AppendLine($"--- Result {i + 1} [{result.Source}] ---");
                output.AppendLine($"Conversation: {result.ConversationId}");

                if (!string.IsNullOrEmpty(result.ProjectId))
                {
                    output.AppendLine($"Project: {result.ProjectId}");
                }

                output.AppendLine($"Role: {result.Role}");
                if (result.Importance != null)
                {
                    output.AppendLine($"Importance: {result.Importance}/10 (tagged by the user)");
                }

                output.AppendLine($"Origin: {FormatOrigin(result.Origin)}");
                output.AppendLine($"Relevance: {FormatRelevance(result)}");
                output.AppendLine();
                output.AppendLine("Snippet:");
                output.AppendLine(result.Snippet);
                output.AppendLine();
                
                // Show timestamp if available
                if (!string.IsNullOrEmpty(result.Timestamp))
                {
                    if (DateTime.TryParse(result.Timestamp, out var dt))
                    {
                        output.AppendLine($"Indexed: {dt:yyyy-MM-dd HH:mm:ss} UTC");
                    }
                }
                
                output.AppendLine();
            }

            var scopeLabel = remoteDeviceId == null ? "" : $" on '{remoteDeviceId}'";
            output.AppendLine($"[Searched {totalIndexed} messages across {totalConversations} conversations{scopeLabel}]");
        }

        GoalMemory.AppendDecisions(output, decisions);

        var metadata = new Dictionary<string, object>
        {
            ["query"] = parameters.Query!,
            ["resultCount"] = results.Count,
            ["searchedMessages"] = totalIndexed,
            ["indexedConversations"] = totalConversations,
            ["results"] = results.Select(r => new
            {
                conversationId = r.ConversationId,
                snippet = r.Snippet,
                role = r.Role,
                rank = r.Rank,
                source = r.Source,
                origin = r.Origin
            }).ToList()
        };
        if (remoteDeviceId != null)
        {
            metadata["deviceId"] = remoteDeviceId;
        }

        return new ToolResult
        {
            Title = results.Count == 0 ? "No results found" : $"Found {results.Count} conversation(s)",
            Output = output.ToString(),
            Metadata = metadata
        };
    }

    /// <summary>
    /// One line, when any result is a compaction summary, saying what "compressed" means: the
    /// model reading these results has to know that a summary is a lossy account and that the
    /// messages it condensed may be listed separately as raw. Nothing is printed when every
    /// result is raw, so the ordinary case reads exactly as it did.
    /// </summary>
    internal static void AppendOriginLegend(StringBuilder output, IReadOnlyList<ConversationSearchResult> results)
    {
        if (output == null || results == null)
        {
            return;
        }

        var compressed = results.Count(r => r.Origin == SearchOrigins.Compressed);
        if (compressed == 0)
        {
            return;
        }

        AutomatonDebug.Log($"RememberTool.AppendOriginLegend: {compressed} of {results.Count} result(s) are compaction summaries");
        output.AppendLine($"Note: {compressed} result(s) are marked 'compressed' - summaries written when a conversation was compacted, not messages as sent. A summary is lossy. Results marked 'raw' are verbatim messages; where both describe the same event, prefer the raw one for exact facts.");
        output.AppendLine();
    }

    /// <summary>
    /// Leaves out results the user tagged 0 - irrelevant - and says how many were left out. The
    /// user's judgement beats the ranker's: a memory they marked as noise should not reach the
    /// model however well it scored.
    /// </summary>
    internal static List<ConversationSearchResult> OmitIrrelevant(List<ConversationSearchResult> results, StringBuilder output)
    {
        if (results == null || results.Count == 0)
        {
            return results ?? new List<ConversationSearchResult>();
        }

        var kept = results.Where(r => r.Importance != 0).ToList();
        var omitted = results.Count - kept.Count;
        if (omitted > 0)
        {
            AutomatonDebug.Log($"RememberTool.OmitIrrelevant: left out {omitted} result(s) tagged irrelevant");
            output?.AppendLine($"Note: {omitted} result(s) the user tagged as irrelevant were left out.");
            output?.AppendLine();
        }

        return kept;
    }

    /// <summary>
    /// Leaves out the conversation the tool is running in. Its messages are indexed within
    /// seconds, so the question just asked comes back as the top hit for itself - true, and
    /// useless to the model, which already has this conversation in front of it.
    /// </summary>
    internal static List<ConversationSearchResult> OmitCurrentConversation(List<ConversationSearchResult> results, string? currentSessionId)
    {
        return OmitCurrentConversation(results, currentSessionId, out _);
    }

    /// <summary>How many extra results are asked for, to cover what the current conversation would have taken.</summary>
    internal const int OverFetch = 5;

    internal static List<ConversationSearchResult> OmitCurrentConversation(List<ConversationSearchResult> results, string? currentSessionId, out int omitted)
    {
        omitted = 0;
        if (results == null || results.Count == 0 || string.IsNullOrWhiteSpace(currentSessionId))
        {
            return results ?? new List<ConversationSearchResult>();
        }

        var kept = results.Where(r => !string.Equals(r.ConversationId, currentSessionId, StringComparison.Ordinal)).ToList();
        omitted = results.Count - kept.Count;
        if (omitted > 0)
        {
            AutomatonDebug.Log($"RememberTool.OmitCurrentConversation: left out {omitted} hit(s) from the current conversation {currentSessionId}");
        }

        return kept;
    }

    /// <summary>
    /// One line saying the current conversation matched and was left out. Without it a test
    /// that searched for a phrase from the conversation it ran in read the omission as lost
    /// recall.
    /// </summary>
    internal static void AppendCurrentConversationNote(StringBuilder output, int omitted)
    {
        if (output == null || omitted <= 0)
        {
            return;
        }

        output.AppendLine("Note: this conversation also matched and was left out - it is already in your context.");
        output.AppendLine();
    }

    /// <summary>The origin in words, for the tool output.</summary>
    internal static string FormatOrigin(string? origin)
    {
        return SearchOrigins.Normalize(origin) == SearchOrigins.Compressed
            ? "compressed (compaction summary; lossy)"
            : "raw (verbatim message)";
    }

    /// <summary>
    /// How good a match this is, in words, taking the kind of match into account.
    /// </summary>
    /// <remarks>
    /// A keyword hit carries a bm25 rank, which is negative and better the more negative it is.
    /// A hit found by meaning carries a cosine distance, which is between 0 and 2 and better the
    /// smaller it is. Passing one through the other's bands is not a rounding error: every cosine
    /// distance is greater than -1, so a semantic hit scored as bm25 reads "Very High" no matter
    /// how distant it actually was.
    ///
    /// The distance bands below are a first estimate and want calibrating against real queries -
    /// see SEARCH.md. They affect what the model is told about a result, not which results it is
    /// given.
    /// </remarks>
    internal static string FormatRelevance(ConversationSearchResult result)
    {
        if (result == null)
        {
            return "Unknown";
        }

        if (result.Distance == null)
        {
            return FormatRelevance(result.Rank);
        }

        var distance = $"distance {result.Distance.Value:0.00}";
        var semantic = FormatDistance(result.Distance.Value);
        if (result.MatchKind != MatchKinds.Both)
        {
            return $"{semantic} (by meaning, {distance})";
        }

        // Found both ways, so report the better of the two readings and say so.
        var lexical = FormatRelevance(result.Rank);
        var better = Strength(lexical) >= Strength(semantic) ? lexical : semantic;
        return $"{better} (keyword and meaning, {distance}, bm25 {result.Rank:0.0})";
    }

    /// <summary>
    /// Cosine distance to words. Lower is nearer. Set from the measurement in SEARCH.md §9:
    /// clear true positives sat under 0.30, the rest of the true ones under 0.38, and the
    /// service drops anything past <see cref="ConversationSearchService.MaxSemanticDistance"/>
    /// (0.45), so "Low" is only ever seen when that floor has been lifted.
    /// </summary>
    internal static string FormatDistance(double distance)
    {
        if (distance < 0.30) return "Very High";
        if (distance < 0.38) return "High";
        if (distance <= ConversationSearchService.MaxSemanticDistance) return "Medium";
        return "Low";
    }

    private static int Strength(string relevance) => relevance switch
    {
        "Very High" => 3,
        "High" => 2,
        "Medium" => 1,
        _ => 0
    };

    /// <summary>
    /// Formats bm25 rank score to a human-readable relevance string.
    /// </summary>
    internal static string FormatRelevance(double rank)
    {
        // bm25() is negative and better the more negative it is, and these bands had that the
        // wrong way round: a score near zero - a common word matched once in a long row - read
        // "Very High", and a strong match at -12 read "Low". The live test showed exactly that:
        // the one row holding the exact phrase was labelled Low while nine weak matches were
        // labelled High. Zero is what the literal-substring fallback reports, and that is a
        // match of unknown strength rather than a strong one.
        if (rank <= -10) return "Very High";
        if (rank <= -5) return "High";
        if (rank <= -1) return "Medium";
        return "Low";
    }

    /// <summary>
    /// Parses the user-supplied source string into a SearchSource enum value.
    /// Defaults to Chats for backward compatibility.
    /// </summary>
    internal static SearchSource ParseSearchSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return SearchSource.Chats;
        }

        return source.Trim().ToLowerInvariant() switch
        {
            "dreams" or "dream" => SearchSource.Dreams,
            "both" or "all" => SearchSource.Both,
            _ => SearchSource.Chats
        };
    }
}

/// <summary>
/// Tool for rebuilding the conversation search index.
/// Useful for maintenance or after data migration.
/// </summary>
public class RebuildSearchIndexTool : BaseTool<RebuildSearchIndexToolParameters>
{
    public override string Id => "rebuild_search_index";

    public override string Description => "Rebuilds the full-text search index for conversation history. " +
        "Use this if search results seem outdated or incomplete. This operation may take a moment for large histories.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["confirm"] = Property("boolean", "Must be true to confirm the rebuild operation.")
        },
        new List<string> { "confirm" });

    protected override Task<ToolResult> ExecuteInternalAsync(RebuildSearchIndexToolParameters parameters, ToolContext context)
    {
        if (parameters.Confirm != true)
        {
            throw new ArgumentException("confirm must be true to rebuild the index");
        }

        var searchService = ConversationSearchService.Instance;

        // The index is written by one process per machine. Anywhere else a rebuild is not
        // refused, it simply does not happen - so say that rather than report a rebuild that
        // did not occur. See SEARCH.md.
        if (!searchService.CanIndex)
        {
            return Task.FromResult(new ToolResult
            {
                Title = "Index not rebuilt here",
                Output = "The search index is maintained by another process on this machine, which reconciles it against the stored conversations on a timer. Nothing was rebuilt from here.",
                Metadata = new Dictionary<string, object>
                {
                    ["conversationsIndexed"] = searchService.GetIndexedCount(),
                    ["messagesIndexed"] = searchService.GetTotalMessagesIndexed()
                }
            });
        }

        searchService.RebuildIndex();

        var countAfter = searchService.GetIndexedCount();
        var messagesIndexed = searchService.GetTotalMessagesIndexed();

        return Task.FromResult(new ToolResult
        {
            Title = "Index rebuilt",
            Output = $"Search index has been rebuilt.\n" +
                     $"Conversations indexed: {countAfter}\n" +
                     $"Total messages indexed: {messagesIndexed}",
            Metadata = new Dictionary<string, object>
            {
                ["conversationsIndexed"] = countAfter,
                ["messagesIndexed"] = messagesIndexed
            }
        });
    }
}

/// <summary>
/// Parameters for rebuilding the search index.
/// </summary>
public class RebuildSearchIndexToolParameters
{
    /// <summary>
    /// Must be true to confirm the rebuild operation.
    /// </summary>
    public bool? Confirm { get; set; }
}

/// <summary>
/// Tool for global search across all projects and threads.
/// Searches conversation history without project filtering.
/// </summary>
public class RememberGlobalTool : BaseTool<RememberGlobalToolParameters>
{
    public override string Id => "remember_global";

    public override string Description => "Search ALL conversation history across ALL projects and threads, both by keyword and by meaning. " +
        "Unlike 'remember', which is scoped to the current project, this searches the global index. " +
        "Each result says how it matched, so a snippet containing none of your search terms is a genuine " +
        "match by meaning rather than a mistake.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["query"] = Property("string",
                "The search query. Supports FTS5 syntax: " +
                "AND/OR/NOT operators, quoted phrases for exact matching, " +
                "asterisk* for prefix matching."),
            ["maxResults"] = new JsonSchemaProperty
            {
                Type = "integer",
                Description = "Optional maximum number of results to return. Defaults to 10.",
                Minimum = 1,
                Maximum = 50
            },
            ["source"] = Property("string",
                "Which conversation pool to search globally: 'chats' (default), 'dreams', or 'both'.",
                new List<string> { "chats", "dreams", "both" }),
            ["goalId"] = Property("string",
                "Optional. Only search the conversations that worked on this project goal, and the decisions recorded on it. " +
                "Use it to pick a goal back up: what was tried, what was decided and why."),
            ["deviceId"] = Property("string",
                "Optional. Remote Automaton peer to search instead of the local index. " +
                "Accepts either the device ID (GUID) or the device name.")
        },
        new List<string> { "query" });

    protected override async Task<ToolResult> ExecuteInternalAsync(RememberGlobalToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Query))
        {
            throw new ArgumentException("query is required and cannot be empty");
        }

        var searchService = ConversationSearchService.Instance;
        var maxResults = parameters.MaxResults ?? 10;
        var source = RememberTool.ParseSearchSource(parameters.Source);
        string? remoteDeviceId = string.IsNullOrWhiteSpace(parameters.DeviceId) ? null : parameters.DeviceId!.Trim();

        AutomatonDebug.Log($"RememberGlobalTool: Search - query='{parameters.Query}', maxResults={maxResults}, source={source}, deviceId={remoteDeviceId ?? "<local>"}");

        List<ConversationSearchResult> results;
        var omittedCurrent = 0;
        var decisions = new List<GoalJournalHit>();
        int totalIndexed;
        int totalConversations;

        if (remoteDeviceId != null)
        {
            var rpc = RemoteSessionService.Current;
            if (rpc == null)
            {
                throw new InvalidOperationException("Remote search requested but no RemoteSessionService is active on this device.");
            }

            var response = await rpc.SearchRemoteMemoryAsync(
                remoteDeviceId,
                parameters.Query,
                maxResults,
                parameters.Source ?? "chats",
                projectFilter: null,
                global: true,
                cancellationToken: context.CancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(response.Error))
            {
                throw new InvalidOperationException($"Remote device returned error: {response.Error}");
            }

            results = response.Hits.Select(h => new ConversationSearchResult
            {
                ConversationId = h.ConversationId,
                SessionId = h.ConversationId,
                ProjectId = h.ProjectId,
                Role = h.Role,
                Snippet = h.Snippet,
                Rank = h.Rank,
                Source = h.Source,
                Timestamp = h.Timestamp,
                Origin = SearchOrigins.Normalize(h.Origin)
            }).ToList();
            totalIndexed = response.TotalMessagesIndexed;
            totalConversations = response.IndexedConversations;
        }
        else
        {
            // Search without project filter for global results
            var goalFilter = GoalMemory.Resolve(parameters.GoalId, context, global: true);
            if (goalFilter.NotFound)
            {
                return new ToolResult { Title = "Goal not found", Output = $"Goal not found: {parameters.GoalId}. No search was run." };
            }

            results = await searchService.SearchAsync(parameters.Query, goalFilter.Active ? GoalMemory.GoalOverFetch : maxResults + RememberTool.OverFetch, projectId: null, source, cancellationToken: context.CancellationToken);
            results = goalFilter.Apply(results);
            results = RememberTool.OmitCurrentConversation(results, context.SessionId, out omittedCurrent);
            results = results.Take(maxResults).ToList();
            decisions = GoalMemory.Decisions(null, parameters.Query, goalFilter, global: true);
            totalIndexed = searchService.GetTotalMessagesIndexed();
            totalConversations = searchService.GetIndexedCount();
        }

        // Format the results
        var output = new StringBuilder();

        if (results.Count == 0)
        {
            output.AppendLine(remoteDeviceId == null
                ? "No matching conversations found in global search."
                : $"No matching conversations found in global search on device '{remoteDeviceId}'.");
            output.AppendLine();
            output.AppendLine("Tips:");
            output.AppendLine("• Try simpler search terms");
            output.AppendLine("• Use quotes for exact phrase matching: \"exact phrase\"");
            output.AppendLine("• Use asterisk for prefix matching: config*");
        }
        else
        {
            output.AppendLine(remoteDeviceId == null
                ? $"Found {results.Count} matching conversation(s) across ALL projects:"
                : $"Found {results.Count} matching conversation(s) across ALL projects on device '{remoteDeviceId}':");
            output.AppendLine();
            RememberTool.AppendOriginLegend(output, results);
            RememberTool.AppendCurrentConversationNote(output, omittedCurrent);
            results = RememberTool.OmitIrrelevant(results, output);

            for (int i = 0; i < results.Count; i++)
            {
                var result = results[i];
                output.AppendLine($"--- Result {i + 1} [{result.Source}] ---");
                output.AppendLine($"Conversation: {result.ConversationId}");

                if (!string.IsNullOrEmpty(result.ProjectId))
                {
                    output.AppendLine($"Project: {result.ProjectId}");
                }

                output.AppendLine($"Role: {result.Role}");
                if (result.Importance != null)
                {
                    output.AppendLine($"Importance: {result.Importance}/10 (tagged by the user)");
                }

                output.AppendLine($"Origin: {RememberTool.FormatOrigin(result.Origin)}");
                output.AppendLine($"Relevance: {RememberTool.FormatRelevance(result.Rank)}");
                output.AppendLine();
                output.AppendLine("Snippet:");
                output.AppendLine(result.Snippet);
                output.AppendLine();

                if (!string.IsNullOrEmpty(result.Timestamp))
                {
                    if (DateTime.TryParse(result.Timestamp, out var dt))
                    {
                        output.AppendLine($"Indexed: {dt:yyyy-MM-dd HH:mm:ss} UTC");
                    }
                }

                output.AppendLine();
            }

            var scopeLabel = remoteDeviceId == null ? "" : $" on '{remoteDeviceId}'";
            output.AppendLine($"[Searched {totalIndexed} messages across {totalConversations} global conversations{scopeLabel}]");
        }

        GoalMemory.AppendDecisions(output, decisions);

        var metadata = new Dictionary<string, object>
        {
            ["query"] = parameters.Query,
            ["resultCount"] = results.Count,
            ["searchedMessages"] = totalIndexed,
            ["indexedConversations"] = totalConversations,
            ["global"] = true,
            ["results"] = results.Select(r => new
            {
                conversationId = r.ConversationId,
                projectId = r.ProjectId,
                snippet = r.Snippet,
                role = r.Role,
                rank = r.Rank,
                source = r.Source,
                origin = r.Origin
            }).ToList()
        };
        if (remoteDeviceId != null)
        {
            metadata["deviceId"] = remoteDeviceId;
        }

        return new ToolResult
        {
            Title = results.Count == 0 ? "No results found" : $"Found {results.Count} conversation(s)",
            Output = output.ToString(),
            Metadata = metadata
        };
    }
}

/// <summary>
/// Parameters for global remember search.
/// </summary>
public class RememberGlobalToolParameters
{
    /// <summary>
    /// The search query.
    /// </summary>
    public string Query { get; set; } = "";

    /// <summary>
    /// Optional maximum number of results to return.
    /// </summary>
    public int? MaxResults { get; set; }

    /// <summary>
    /// Which conversation pool to search: "chats" (default), "dreams", or "both".
    /// </summary>
    public string? Source { get; set; }

    /// <summary>
    /// Optional. Device ID of a remote Automaton peer to search instead of the local index.
    /// </summary>
    public string? DeviceId { get; set; }

    /// <summary>Optional. Restrict the search to the conversations that worked on this project goal.</summary>
    public string? GoalId { get; set; }
}

/// <summary>
/// Tool for retrieving a full conversation by its ID.
/// Use this after finding a conversation via 'remember' or 'remember_global' to get the complete message history.
/// </summary>
public class GetConversationTool : BaseTool<GetConversationToolParameters>
{
    public override string Id => "get_conversation";

    public override string Description => "Retrieves the full conversation history for a given conversation ID. " +
        "Use this after finding relevant conversations via 'remember' or 'remember_global' to get all messages. " +
        "Returns the complete conversation with all messages, roles, and content.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["conversationId"] = Property("string",
                "The conversation ID (SessionId) to retrieve. " +
                "This can be found from search results via 'remember' or 'remember_global'."),
            ["maxMessages"] = new JsonSchemaProperty
            {
                Type = "integer",
                Description = "Optional maximum number of messages to return. Defaults to 100. Use 0 for all messages.",
                Minimum = 0,
                Maximum = 1000
            },
            ["deviceId"] = Property("string",
                "Optional. Remote Automaton peer to fetch the conversation from instead of the local store. " +
                "Accepts either the device ID (GUID) or the device name. " +
                "Pair with a deviceId from a previous remote remember/remember_global call.")
        },
        new List<string> { "conversationId" });

    protected override async Task<ToolResult> ExecuteInternalAsync(GetConversationToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.ConversationId))
        {
            throw new ArgumentException("conversationId is required");
        }

        string? remoteDeviceId = string.IsNullOrWhiteSpace(parameters.DeviceId) ? null : parameters.DeviceId!.Trim();
        var maxMessages = parameters.MaxMessages ?? 100;

        if (remoteDeviceId != null)
        {
            var rpc = RemoteSessionService.Current;
            if (rpc == null)
            {
                throw new InvalidOperationException("Remote fetch requested but no RemoteSessionService is active on this device.");
            }

            var response = await rpc.GetRemoteConversationAsync(
                remoteDeviceId,
                parameters.ConversationId,
                maxMessages,
                cancellationToken: context.CancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(response.Error))
            {
                throw new InvalidOperationException($"Remote device returned error: {response.Error}");
            }

            if (!response.Found)
            {
                return new ToolResult
                {
                    Title = "Conversation not found",
                    Output = $"No conversation found on device '{remoteDeviceId}' with ID: {parameters.ConversationId}",
                    Metadata = new Dictionary<string, object>
                    {
                        ["conversationId"] = parameters.ConversationId,
                        ["deviceId"] = remoteDeviceId,
                        ["found"] = false
                    }
                };
            }

            var remoteOutput = new StringBuilder();
            remoteOutput.AppendLine($"# Conversation: {response.SessionId} (from device '{remoteDeviceId}')");
            remoteOutput.AppendLine($"Project: {response.ProjectId ?? "(none)"}");
            remoteOutput.AppendLine($"Messages: {response.TotalMessages}");
            if (!string.IsNullOrEmpty(response.LastSavedAt))
            {
                remoteOutput.AppendLine($"Last Saved: {response.LastSavedAt}");
            }
            remoteOutput.AppendLine();
            remoteOutput.AppendLine("--- Messages ---");
            remoteOutput.AppendLine();

            foreach (var msg in response.Messages)
            {
                remoteOutput.AppendLine($"**{(msg.Role ?? string.Empty).ToUpper()}**");
                remoteOutput.AppendLine(msg.Content);
                remoteOutput.AppendLine();
            }

            return new ToolResult
            {
                Title = $"Conversation: {(response.SessionId.Length > 0 ? response.SessionId[..Math.Min(8, response.SessionId.Length)] : "?")}... ({response.TotalMessages} messages, from '{remoteDeviceId}')",
                Output = remoteOutput.ToString(),
                Metadata = new Dictionary<string, object>
                {
                    ["conversationId"] = response.SessionId,
                    ["deviceId"] = remoteDeviceId,
                    ["projectId"] = response.ProjectId ?? "",
                    ["found"] = true,
                    ["parsed"] = true,
                    ["messageCount"] = response.TotalMessages,
                    ["messages"] = response.Messages.Select(m => new
                    {
                        role = m.Role,
                        contentLength = m.Content?.Length ?? 0
                    }).ToList()
                }
            };
        }

        var db = ConfigDatabase.Instance;

        // Query the conversation state - try both Id (file path) and SessionId (from JSON).
        // The FTS index stores SessionId, but ConversationState table Id is the file path.
        // Accept either an exact match or a prefix match so callers can pass short IDs
        // (e.g. the first 8 chars previously surfaced by remember/remember_global output).
        var idPrefix = parameters.ConversationId + "%";
        var row = db.Query(
            @"SELECT Id, ProjectId, State,
              json_extract(State, '$.sessionId') as SessionId
              FROM ConversationState
              WHERE Id = @Id
                 OR json_extract(State, '$.sessionId') = @Id
                 OR Id LIKE @IdPrefix
                 OR json_extract(State, '$.sessionId') LIKE @IdPrefix
              LIMIT 1",
            new Microsoft.Data.Sqlite.SqliteParameter("@Id", parameters.ConversationId),
            new Microsoft.Data.Sqlite.SqliteParameter("@IdPrefix", idPrefix))
            .FirstOrDefault();

        if (row == null)
        {
            return new ToolResult
            {
                Title = "Conversation not found",
                Output = $"No conversation found with ID: {parameters.ConversationId}",
                Metadata = new Dictionary<string, object>
                {
                    ["conversationId"] = parameters.ConversationId,
                    ["found"] = false
                }
            };
        }

        var stateJson = row["State"] as string;
        var projectId = row["ProjectId"] as string;

        if (string.IsNullOrEmpty(stateJson))
        {
            return new ToolResult
            {
                Title = "Conversation state empty",
                Output = $"Conversation found but state is empty: {parameters.ConversationId}",
                Metadata = new Dictionary<string, object>
                {
                    ["conversationId"] = parameters.ConversationId,
                    ["found"] = true,
                    ["hasState"] = false
                }
            };
        }

        var state = System.Text.Json.JsonSerializer.Deserialize<ConversationState>(stateJson, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        if (state == null)
        {
            return new ToolResult
            {
                Title = "Failed to parse conversation",
                Output = $"Conversation found but failed to parse: {parameters.ConversationId}",
                Metadata = new Dictionary<string, object>
                {
                    ["conversationId"] = parameters.ConversationId,
                    ["found"] = true,
                    ["parsed"] = false
                }
            };
        }

        var messages = state.Messages.AsEnumerable();

        if (maxMessages > 0 && state.Messages.Count > maxMessages)
        {
            messages = messages.TakeLast(maxMessages);
        }

        var output = new StringBuilder();
        output.AppendLine($"# Conversation: {state.SessionId}");
        output.AppendLine($"Project: {projectId ?? "(none)"}");
        output.AppendLine($"Messages: {state.Messages.Count}");
        if (state.LastSavedAt != default)
        {
            output.AppendLine($"Last Saved: {state.LastSavedAt:yyyy-MM-dd HH:mm:ss}");
        }
        output.AppendLine();
        output.AppendLine("--- Messages ---");
        output.AppendLine();

        foreach (var msg in messages)
        {
            output.AppendLine($"**{msg.Role.ToUpper()}**");
            output.AppendLine(msg.Content);
            output.AppendLine();
        }

        return new ToolResult
        {
            Title = $"Conversation: {state.SessionId[..Math.Min(8, state.SessionId.Length)]}... ({state.Messages.Count} messages)",
            Output = output.ToString(),
            Metadata = new Dictionary<string, object>
            {
                ["conversationId"] = state.SessionId,
                ["projectId"] = projectId ?? "",
                ["found"] = true,
                ["parsed"] = true,
                ["messageCount"] = state.Messages.Count,
                ["messages"] = messages.Select(m => new
                {
                    role = m.Role,
                    contentLength = m.Content?.Length ?? 0
                }).ToList()
            }
        };
    }
}

/// <summary>
/// Parameters for getting a conversation.
/// </summary>
public class GetConversationToolParameters
{
    /// <summary>
    /// The conversation ID to retrieve.
    /// </summary>
    public string ConversationId { get; set; } = "";

    /// <summary>
    /// Optional maximum number of messages to return.
    /// </summary>
    public int? MaxMessages { get; set; }

    /// <summary>
    /// Optional. Device ID of a remote Automaton peer to fetch the conversation from
    /// instead of the local store.
    /// </summary>
    public string? DeviceId { get; set; }
}

/// <summary>
/// Goals as a source of memory for the remember tools (GOALSUPDATE.md 10): narrowing a search
/// to the conversations that worked on a goal, and surfacing what was decided on it.
/// </summary>
internal static class GoalMemory
{
    /// <summary>
    /// How many conversations are fetched before narrowing to a goal's. Search returns one hit
    /// per conversation, so this is the number of matching conversations looked through.
    /// </summary>
    public const int GoalOverFetch = 200;

    internal sealed class Filter
    {
        public bool Active { get; init; }
        public bool NotFound { get; init; }
        public string? GoalId { get; init; }
        public HashSet<string> SessionIds { get; init; } = new(StringComparer.Ordinal);

        public List<ConversationSearchResult> Apply(List<ConversationSearchResult> results)
        {
            if (!Active || results == null)
            {
                return results ?? new List<ConversationSearchResult>();
            }

            var kept = results.Where(result => SessionIds.Contains(result.ConversationId)).ToList();
            AutomatonDebug.Log($"GoalMemory.Apply: goal {GoalId} - kept {kept.Count} of {results.Count} conversation(s), {SessionIds.Count} linked");
            return kept;
        }
    }

    /// <summary>
    /// Resolves the goal before anything is searched. In a project chat the goal must be in that
    /// project; remember_global crosses projects by design, and so resolves it anywhere.
    /// </summary>
    public static Filter Resolve(string? goalId, ToolContext context, bool global)
    {
        if (string.IsNullOrWhiteSpace(goalId))
        {
            return new Filter();
        }

        try
        {
            var service = GoalToolServices.Create();
            var caller = global || string.IsNullOrWhiteSpace(context?.ProjectId)
                ? GoalCaller.ForSystem()
                : GoalCaller.ForModel(context!.ProjectId!, context.SessionId);

            if (!global && string.IsNullOrWhiteSpace(context?.ProjectId))
            {
                AutomatonDebug.LogWarning($"GoalMemory.Resolve: goalId given to remember in a chat with no project - refused; use remember_global");
                return new Filter { NotFound = true, GoalId = goalId };
            }

            var sessions = service.LinkedSessionIds(caller, goalId!.Trim());
            return new Filter { Active = true, GoalId = goalId.Trim(), SessionIds = sessions };
        }
        catch (GoalNotFoundException)
        {
            return new Filter { NotFound = true, GoalId = goalId };
        }
    }

    public static List<GoalJournalHit> Decisions(string? projectId, string query, Filter filter, bool global)
    {
        if (!global && string.IsNullOrWhiteSpace(projectId))
        {
            return new List<GoalJournalHit>();
        }

        try
        {
            return GoalToolServices.Create().SearchJournal(global ? null : projectId, query, filter.Active ? filter.GoalId : null, max: 5);
        }
        catch (Exception ex)
        {
            // Memory of decisions is an extra; the conversation search already succeeded.
            AutomatonDebug.LogError($"GoalMemory.Decisions: journal search failed - {ex.Message}");
            return new List<GoalJournalHit>();
        }
    }

    public static void AppendDecisions(StringBuilder output, List<GoalJournalHit> decisions)
    {
        if (output == null || decisions == null || decisions.Count == 0)
        {
            return;
        }

        output.AppendLine();
        output.AppendLine("--- Recorded on project goals (written deliberately at the time, not recovered from chat) ---");
        foreach (var hit in decisions)
        {
            var content = hit.Entry.Content.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (content.Length > 400)
            {
                content = content.Substring(0, 399).TrimEnd() + "…";
            }

            output.AppendLine($"[{hit.Entry.Kind.ToLowerInvariant()}] {hit.Entry.CreatedAt:yyyy-MM-dd} on goal \"{hit.GoalTitle}\" ({hit.GoalId}): {content}");
        }
    }
}
