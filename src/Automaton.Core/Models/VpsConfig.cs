using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

/// <summary>
/// Settings for the model's own computer - the VirtualBox VPS (XVPS.md). Lives in AppConfig like
/// the other tool settings. Memory and processors are not kept here: they belong to the machine,
/// and the settings page reads and changes them on VirtualBox directly.
/// </summary>
public class VpsConfig
{
    public const string DefaultMachineName = "automaton-vps";

    /// <summary>
    /// Offer the VPS to chats: the vps tool, and machine=vps on cu_begin. On by default - the tool
    /// says plainly when this computer has no VirtualBox or no such machine.
    /// </summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>The VirtualBox machine that is the VPS.</summary>
    [JsonPropertyName("machineName")]
    public string MachineName { get; set; } = DefaultMachineName;

    /// <summary>
    /// The guest account commands and copies run as. Empty uses guest-credentials.txt beside the
    /// machine's folder, which is where the set-up left it.
    /// </summary>
    [JsonPropertyName("guestUser")]
    public string GuestUser { get; set; } = string.Empty;

    /// <summary>
    /// Its password, kept in config.db with the rest of AppConfig, as provider API keys are. Never
    /// shown to the model: it goes to VirtualBox in a temporary file and to sudo inside the guest.
    /// </summary>
    [JsonPropertyName("guestPassword")]
    public string GuestPassword { get; set; } = string.Empty;
}
