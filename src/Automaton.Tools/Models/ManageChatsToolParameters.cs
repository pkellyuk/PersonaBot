using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class ManageChatsToolParameters
{
    [JsonPropertyName("action")]
    public string? Action { get; set; }

    /// <summary>The chat to act on: its id or its exact name. Omitted means the chat the model is in.</summary>
    [JsonPropertyName("chat")]
    public string? Chat { get; set; }

    /// <summary>The new name, for rename.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Narrows list, or a name lookup, to one project by id or name.</summary>
    [JsonPropertyName("project")]
    public string? Project { get; set; }

    /// <summary>For list: archived chats as well as the others.</summary>
    [JsonPropertyName("includeArchived")]
    public bool? IncludeArchived { get; set; }

    /// <summary>For list: only the archived chats.</summary>
    [JsonPropertyName("archivedOnly")]
    public bool? ArchivedOnly { get; set; }

    /// <summary>For list: this device's chats and every connected device's.</summary>
    [JsonPropertyName("allDevices")]
    public bool? AllDevices { get; set; }
}
