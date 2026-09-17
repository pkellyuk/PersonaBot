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

    /// <summary>
    /// Optional. Device ID of a remote Automaton peer to search instead of the local index.
    /// When set, the tool issues an RPC to that device's RememberSearch handler and returns
    /// its results. Use the topology snapshot to find peer device IDs.
    /// </summary>
    public string? DeviceId { get; set; }

    /// <summary>
    /// Optional. Restrict the search to the conversations that worked on this project goal,
    /// and the decisions recorded on it. Local searches only.
    /// </summary>
    public string? GoalId { get; set; }
}
