using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Cli.Services;

internal sealed record CliTopologyLimits(int Devices = 129, int PayloadCharacters = 524288, long MetadataBytes = 1048576);

/// <summary>CLI-only topology admission; the transport frame limit remains independent.</summary>
internal sealed class CliTopologyPolicy : IConnectionTopologyPolicy
{
    internal const int MaximumPeers = 128;
    private readonly CliTopologyLimits _limits;
    public CliTopologyPolicy() : this(new()) { }
    internal CliTopologyPolicy(CliTopologyLimits limits)
    {
        if (limits.Devices < 1 || limits.PayloadCharacters < 1 || limits.MetadataBytes < 1) throw new ArgumentOutOfRangeException(nameof(limits));
        _limits = limits;
    }

    public bool TryValidate(ConnectionEnvelope envelope, string authenticatedMasterDeviceId, out string? refusal)
    {
        refusal = null;
        bool Refuse(string reason, out string? message) { message = "Topology update refused: " + reason + ". Last accepted devices were retained."; return false; }
        try
        {
            if (string.IsNullOrWhiteSpace(authenticatedMasterDeviceId) || envelope.SourceDeviceId != authenticatedMasterDeviceId)
                return Refuse("the source is not the authenticated relay", out refusal);
            if (!Object(envelope.Body, out var body) || !body.TryGetValue("devices", out var devices) || devices.ValueKind != JsonValueKind.Array)
                return Refuse("invalid snapshot shape", out refusal);
            // Count before copying JSON or allocating the device DTO list.
            if (devices.GetArrayLength() > _limits.Devices) return Refuse("device count exceeds the CLI limit", out refusal);
            if (envelope.Body.GetRawText().Length > _limits.PayloadCharacters) return Refuse("snapshot payload exceeds the CLI limit", out refusal);
            long bytes = 256;
            if (!Text(body, "masterDeviceId", 128, required: true, ref bytes, out var master) || master != authenticatedMasterDeviceId)
                return Refuse("invalid master identity", out refusal);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var device in devices.EnumerateArray())
            {
                bytes += 512;
                if (!Object(device, out var fields) || !Text(fields, "deviceId", 128, true, ref bytes, out var id) || !ids.Add(id!) ||
                    !Text(fields, "deviceName", 4096, false, ref bytes, out _) || !Text(fields, "platform", 128, false, ref bytes, out _) ||
                    !Text(fields, "role", 32, false, ref bytes, out _) || !Text(fields, "status", 64, false, ref bytes, out _))
                    return Refuse("invalid, duplicate or oversized device metadata", out refusal);
                if (fields.TryGetValue("capabilities", out var capabilities))
                {
                    if (capabilities.ValueKind != JsonValueKind.Array || capabilities.GetArrayLength() > 64) return Refuse("invalid or excessive capabilities", out refusal);
                    foreach (var capability in capabilities.EnumerateArray())
                    {
                        if (capability.ValueKind != JsonValueKind.String) return Refuse("invalid capability metadata", out refusal);
                        var text = capability.GetString()!;
                        if (text.Length > 128 || text.Any(char.IsControl)) return Refuse("invalid or oversized capability metadata", out refusal);
                        bytes += 32 + 2L * text.Length;
                    }
                }
                if (bytes > _limits.MetadataBytes) return Refuse("retained metadata exceeds the CLI budget", out refusal);
            }
            if (!ids.Contains(master!)) return Refuse("the relay is missing from the snapshot", out refusal);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return Refuse("malformed snapshot metadata", out refusal);
        }
    }

    internal static bool ValidRegistration(string id, RegisterHelloBody body)
    {
        static bool Valid(string? value, int length, bool required = false) => value != null && value.Length <= length && (!required || !string.IsNullOrWhiteSpace(value)) && !value.Any(char.IsControl);
        return Valid(id, 128, true) && Valid(body.DeviceName, 4096) && Valid(body.Platform, 128) && body.Capabilities is { Length: <= 64 } && body.Capabilities.All(capability => Valid(capability, 128));
    }

    private static bool Object(JsonElement value, out Dictionary<string, JsonElement> fields)
    {
        fields = new(StringComparer.OrdinalIgnoreCase);
        if (value.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in value.EnumerateObject())
            if (fields.Count >= 32 || !fields.TryAdd(property.Name, property.Value)) return false;
        return true;
    }
    private static bool Text(Dictionary<string, JsonElement> fields, string key, int limit, bool required, ref long bytes, out string? text)
    {
        text = null;
        if (!fields.TryGetValue(key, out var element)) return !required;
        if (element.ValueKind != JsonValueKind.String) return false;
        text = element.GetString();
        if (text == null || text.Length > limit || text.Any(char.IsControl) || required && string.IsNullOrWhiteSpace(text)) return false;
        bytes += 32 + 2L * text.Length; return true;
    }
}
