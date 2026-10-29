using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

// The Inbox on a Director client (XADVPS.md §0f): each desktop's Inbox - questions a chat asked,
// calendar tasks that failed or need input - listed, marked read and archived from the phone.
// In the director_ family so the master relays them whatever it is. Dependency-free, so
// AndroidHelper can link it.

/// <summary>The Inbox messages between a Director client and a desktop.</summary>
public static class DirectorInboxMessageTypes
{
    public const string TypePrefix = "director_inbox_";

    /// <summary>Client to host: send me your Inbox (an empty body).</summary>
    public const string ListRequest = "director_inbox_list";

    /// <summary>
    /// Host to client: the Inbox (a <see cref="DirectorInboxBody"/>) - in reply to a list or a
    /// mark, and unasked when an item is added, read or archived, to every client that has listed it.
    /// </summary>
    public const string Inbox = "director_inbox_items";

    /// <summary>Client to host: mark an item read, or archive it (a <see cref="DirectorInboxMarkBody"/>).</summary>
    public const string Mark = "director_inbox_mark";
}

/// <summary>What a mark does to an item.</summary>
public static class DirectorInboxActions
{
    public const string Read = "read";
    public const string Archive = "archive";
}

/// <summary>A device's Inbox: the items not archived, newest first.</summary>
public sealed class DirectorInboxBody
{
    [JsonPropertyName("items")]
    public List<DirectorInboxEntry> Items { get; set; } = [];

    [JsonPropertyName("unread")]
    public int Unread { get; set; }
}

/// <summary>One Inbox item as a client sees it.</summary>
public sealed class DirectorInboxEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    /// <summary>Answers it offers, when it is a question.</summary>
    [JsonPropertyName("options")]
    public List<string> Options { get; set; } = [];

    /// <summary>"Unread" or "Read".</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    /// <summary>When it arrived, ISO 8601 UTC.</summary>
    [JsonPropertyName("createdAt")]
    public string CreatedAt { get; set; } = string.Empty;

    /// <summary>The chat it came from (its thread id in the device's tree), when there is one.</summary>
    [JsonPropertyName("chatId")]
    public string? ChatId { get; set; }

    /// <summary>That chat's name.</summary>
    [JsonPropertyName("chatName")]
    public string? ChatName { get; set; }
}

/// <summary>Mark one item read, or archive it.</summary>
public sealed class DirectorInboxMarkBody
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>A <see cref="DirectorInboxActions"/> value.</summary>
    [JsonPropertyName("action")]
    public string Action { get; set; } = DirectorInboxActions.Read;
}
