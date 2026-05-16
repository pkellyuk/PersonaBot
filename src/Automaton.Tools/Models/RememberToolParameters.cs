namespace Automaton.Tools.Models;

/// <summary>
/// Parameters for the Remember tool.
/// </summary>
public class RememberToolParameters
{
    /// <summary>
    /// The search query to find relevant past conversations.
    /// Supports FTS5 syntax: AND, OR, NOT, quotes for phrases, asterisk for prefix matching.
    /// </summary>
    public string Query { get; set; } = "";

    /// <summary>
    /// Optional maximum number of results to return. Defaults to 10.
    /// </summary>
    public int? MaxResults { get; set; }

    /// <summary>
    /// Which conversation pool to search: "chats" (default), "dreams" (curated mirrors only),
    /// or "both" (chats first, then dreams up to the result limit).
    /// </summary>
    public string? Source { get; set; }
}
