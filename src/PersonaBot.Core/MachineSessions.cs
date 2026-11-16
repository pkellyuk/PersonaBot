using System.Security.Cryptography;
using System.Text;

namespace PersonaBot;

/// <summary>Stable chat ownership for concurrent computers, preserving the existing machine's chats.</summary>
public static class MachineSessions
{
    public static void PreserveLegacyChatsFor(string machineId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        System.Diagnostics.Trace.WriteLine($"MachineSessions.PreserveLegacyChatsFor: {machineId} (kept only if no machine owns the legacy chats yet)");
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
        if (owner == machineId)
        {
            System.Diagnostics.Trace.WriteLine($"MachineSessions.ProjectId: {machineId} owns the legacy chats: {persona.Id} keeps project {persona.ProjectId}");
            return persona.ProjectId;
        }
        var key = System.Text.Json.JsonSerializer.Serialize(new[] { machineId, persona.ProjectId });
        var projectId = "personabot-vm-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        System.Diagnostics.Trace.WriteLine($"MachineSessions.ProjectId: {persona.Id} on {machineId} -> {projectId} (legacy owner {owner ?? "none"})");
        return projectId;
    }
}
