using System.Text;
using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

/// <summary>
/// Tool for searching past conversation history using full-text search.
/// Allows the LLM to recall information from previous conversations.
/// </summary>
public class RememberTool : BaseTool<RememberToolParameters>
{
    public override string Id => "remember";

    public override string Description => "Search through all past conversation history using full-text search. " +
        "Returns relevant conversations with snippets showing where the search terms appear. " +
        "Use this when the user asks about something that was discussed in a previous session " +
        "or when historical context might help answer a question.";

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
                new List<string> { "chats", "dreams", "both" })
        },
        new List<string> { "query" });

    protected override Task<ToolResult> ExecuteInternalAsync(RememberToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        AutomatonDebug.Log($"RememberTool.ExecuteInternalAsync: Entry - query={parameters.Query?.Substring(0, Math.Min(50, parameters.Query?.Length ?? 0))}..., source={parameters.Source ?? "chats"}");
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

        // DEBUG: Log the search parameters
        AutomatonDebug.Log($"RememberTool: Search - query='{parameters.Query}', maxResults={maxResults}, projectFilter='{projectFilter ?? "null"}', source={source}");

        // Perform the search with project filter (can be null for workspace-level chat)
        var results = searchService.Search(parameters.Query, maxResults, projectFilter, source);
        
        // DEBUG: Log the result count
        AutomatonDebug.Log($"RememberTool: Search returned {results.Count} results");

        // Format the results
        var output = new StringBuilder();
        
        if (results.Count == 0)
        {
            output.AppendLine("No matching conversations found.");
            output.AppendLine();
            output.AppendLine("Tips:");
            output.AppendLine("• Try simpler search terms");
            output.AppendLine("• Use quotes for exact phrase matching: \"exact phrase\"");
            output.AppendLine("• Use asterisk for prefix matching: config*");
            output.AppendLine("• Check if you're in a project-specific thread (results are filtered to current project)");
        }
        else
        {
            output.AppendLine($"Found {results.Count} matching conversation(s):");
            output.AppendLine();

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
                output.AppendLine($"Relevance: {FormatRelevance(result.Rank)}");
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

            // Add search stats
            var totalIndexed = searchService.GetTotalMessagesIndexed();
            var totalConversations = searchService.GetIndexedCount();
            output.AppendLine($"[Searched {totalIndexed} messages across {totalConversations} conversations]");
        }

        return Task.FromResult(new ToolResult
        {
            Title = results.Count == 0 ? "No results found" : $"Found {results.Count} conversation(s)",
            Output = output.ToString(),
            Metadata = new Dictionary<string, object>
            {
                ["query"] = parameters.Query,
                ["resultCount"] = results.Count,
                ["searchedMessages"] = searchService.GetTotalMessagesIndexed(),
                ["indexedConversations"] = searchService.GetIndexedCount(),
                ["results"] = results.Select(r => new
                {
                    conversationId = r.ConversationId,
                    snippet = r.Snippet,
                    role = r.Role,
                    rank = r.Rank,
                    source = r.Source
                }).ToList()
            }
        });
    }

    /// <summary>
    /// Formats bm25 rank score to a human-readable relevance string.
    /// </summary>
    internal static string FormatRelevance(double rank)
    {
        // bm25() returns negative values where more negative = better match
        // Convert to a more intuitive scale
        if (rank > -1) return "Very High";
        if (rank > -5) return "High";
        if (rank > -10) return "Medium";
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
        var countBefore = searchService.GetIndexedCount();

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

    public override string Description => "Search through ALL conversation history across ALL projects and threads using full-text search. " +
        "Unlike 'remember' which is scoped to the current project, this searches the global index. " +
        "Returns relevant conversations with snippets showing where the search terms appear.";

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
                new List<string> { "chats", "dreams", "both" })
        },
        new List<string> { "query" });

    protected override Task<ToolResult> ExecuteInternalAsync(RememberGlobalToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Query))
        {
            throw new ArgumentException("query is required and cannot be empty");
        }

        var searchService = ConversationSearchService.Instance;
        var maxResults = parameters.MaxResults ?? 10;
        var source = RememberTool.ParseSearchSource(parameters.Source);

        AutomatonDebug.Log($"RememberGlobalTool: Search - query='{parameters.Query}', maxResults={maxResults}, source={source}");

        // Search without project filter for global results
        var results = searchService.Search(parameters.Query, maxResults, projectId: null, source);

        // Format the results
        var output = new StringBuilder();

        if (results.Count == 0)
        {
            output.AppendLine("No matching conversations found in global search.");
            output.AppendLine();
            output.AppendLine("Tips:");
            output.AppendLine("• Try simpler search terms");
            output.AppendLine("• Use quotes for exact phrase matching: \"exact phrase\"");
            output.AppendLine("• Use asterisk for prefix matching: config*");
        }
        else
        {
            output.AppendLine($"Found {results.Count} matching conversation(s) across ALL projects:");
            output.AppendLine();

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

            var totalIndexed = searchService.GetTotalMessagesIndexed();
            var totalConversations = searchService.GetIndexedCount();
            output.AppendLine($"[Searched {totalIndexed} messages across {totalConversations} global conversations]");
        }

        return Task.FromResult(new ToolResult
        {
            Title = results.Count == 0 ? "No results found" : $"Found {results.Count} conversation(s)",
            Output = output.ToString(),
            Metadata = new Dictionary<string, object>
            {
                ["query"] = parameters.Query,
                ["resultCount"] = results.Count,
                ["searchedMessages"] = searchService.GetTotalMessagesIndexed(),
                ["indexedConversations"] = searchService.GetIndexedCount(),
                ["global"] = true,
                ["results"] = results.Select(r => new
                {
                    conversationId = r.ConversationId,
                    projectId = r.ProjectId,
                    snippet = r.Snippet,
                    role = r.Role,
                    rank = r.Rank,
                    source = r.Source
                }).ToList()
            }
        });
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
            }
        },
        new List<string> { "conversationId" });

    protected override Task<ToolResult> ExecuteInternalAsync(GetConversationToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.ConversationId))
        {
            throw new ArgumentException("conversationId is required");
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
            return Task.FromResult(new ToolResult
            {
                Title = "Conversation not found",
                Output = $"No conversation found with ID: {parameters.ConversationId}",
                Metadata = new Dictionary<string, object>
                {
                    ["conversationId"] = parameters.ConversationId,
                    ["found"] = false
                }
            });
        }

        var stateJson = row["State"] as string;
        var projectId = row["ProjectId"] as string;

        if (string.IsNullOrEmpty(stateJson))
        {
            return Task.FromResult(new ToolResult
            {
                Title = "Conversation state empty",
                Output = $"Conversation found but state is empty: {parameters.ConversationId}",
                Metadata = new Dictionary<string, object>
                {
                    ["conversationId"] = parameters.ConversationId,
                    ["found"] = true,
                    ["hasState"] = false
                }
            });
        }

        var state = System.Text.Json.JsonSerializer.Deserialize<ConversationState>(stateJson, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        if (state == null)
        {
            return Task.FromResult(new ToolResult
            {
                Title = "Failed to parse conversation",
                Output = $"Conversation found but failed to parse: {parameters.ConversationId}",
                Metadata = new Dictionary<string, object>
                {
                    ["conversationId"] = parameters.ConversationId,
                    ["found"] = true,
                    ["parsed"] = false
                }
            });
        }

        var maxMessages = parameters.MaxMessages ?? 100;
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

        return Task.FromResult(new ToolResult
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
        });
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
}
