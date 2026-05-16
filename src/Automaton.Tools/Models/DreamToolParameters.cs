using System.Collections.Generic;

namespace Automaton.Tools.Models;

/// <summary>
/// Parameters for the dream_write tool.
/// </summary>
public class DreamWriteToolParameters
{
    /// <summary>
    /// SessionId of the source conversation being curated. The mirror is keyed on this value.
    /// </summary>
    public string SourceSessionId { get; set; } = string.Empty;

    /// <summary>
    /// Short title for the mirror (e.g. the topic being curated).
    /// </summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// Ordered list of curated messages forming the mirror conversation.
    /// </summary>
    public List<DreamMessageInput> Messages { get; set; } = [];
}

/// <summary>
/// A single message in a dream_write call.
/// </summary>
public class DreamMessageInput
{
    public string Role { get; set; } = "assistant";
    public string Content { get; set; } = string.Empty;
}

/// <summary>
/// Parameters for the dream_read tool.
/// </summary>
public class DreamReadToolParameters
{
    /// <summary>
    /// SessionId of the source conversation whose mirror should be retrieved.
    /// </summary>
    public string SourceSessionId { get; set; } = string.Empty;
}

/// <summary>
/// Parameters for the dream_list tool.
/// </summary>
public class DreamListToolParameters
{
    /// <summary>
    /// Optional maximum number of mirrors to return.
    /// </summary>
    public int? Limit { get; set; }

    /// <summary>
    /// If true, list mirrors across all projects (default false — filter to current project).
    /// </summary>
    public bool? AllProjects { get; set; }
}
