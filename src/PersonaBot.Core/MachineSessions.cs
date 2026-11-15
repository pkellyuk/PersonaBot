using System.Security.Cryptography;
using System.Text;

namespace PersonaBot;

/// <summary>Stable chat ownership for concurrent computers, preserving the existing machine's chats.</summary>
public static class MachineSessions
{
    public static void PreserveLegacyChatsFor(string machineId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        PersonaBotDatabase.EnsureReady().Execute(@"INSERT INTO PersonaBotPreferences (Key, Value)
            VALUES ('LegacyChatMachine', @Id) ON CONFLICT(Key) DO NOTHING", ChatStore.P("@Id", machineId));
    }

    public static string ProjectId(string machineId, Persona persona)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        ArgumentNullException.ThrowIfNull(persona);
        PreserveLegacyChatsFor(machineId);
        var owner = PersonaBotDatabase.EnsureReady().ExecuteScalar<string>(
            "SELECT Value FROM PersonaBotPreferences WHERE Key = 'LegacyChatMachine'");
        if (owner == machineId) return persona.ProjectId;
        var key = System.Text.Json.JsonSerializer.Serialize(new[] { machineId, persona.ProjectId });
        return "personabot-vm-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
    }
}
