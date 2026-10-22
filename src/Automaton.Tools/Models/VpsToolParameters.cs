using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

/// <summary>Parameters for the <c>vps</c> tool: managing the model's own computer (XVPS.md §4.3).</summary>
public class VpsToolParameters
{
    /// <summary>status, start, stop, reset, snapshot, restore, delete_snapshot, run, copy_to or copy_from.</summary>
    [JsonPropertyName("action")]
    public string? Action { get; set; }

    /// <summary>run: the bash command line.</summary>
    [JsonPropertyName("command")]
    public string? Command { get; set; }

    /// <summary>run: as root, through sudo.</summary>
    [JsonPropertyName("as_root")]
    public bool AsRoot { get; set; }

    /// <summary>run: the folder to run in; the user's home if omitted.</summary>
    [JsonPropertyName("cwd")]
    public string? Cwd { get; set; }

    /// <summary>run: seconds before the command is killed.</summary>
    [JsonPropertyName("timeout_seconds")]
    public int? TimeoutSeconds { get; set; }

    /// <summary>snapshot, restore, delete_snapshot: the snapshot's name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>snapshot: what it holds, for later.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>stop: power off at once instead of shutting down.</summary>
    [JsonPropertyName("force")]
    public bool Force { get; set; }

    /// <summary>copy_to, copy_from: the full Windows path.</summary>
    [JsonPropertyName("host_path")]
    public string? HostPath { get; set; }

    /// <summary>copy_to, copy_from: the full Linux path.</summary>
    [JsonPropertyName("guest_path")]
    public string? GuestPath { get; set; }

    /// <summary>copy_from: the guest path is a folder.</summary>
    [JsonPropertyName("folder")]
    public bool Folder { get; set; }
}
