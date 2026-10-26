using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Models;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services;

public sealed class DeviceIdentityService
{
    private const string DeviceIdentityKey = "device_identity";

    /// <summary>
    /// Environment variable that gives this process its own device id instead of the
    /// machine-wide stored one. Set by <c>ChatHostSupervisor</c> when it spawns a chat
    /// host, so that two Automaton processes on one machine are distinct nodes in the
    /// device tree. Without it they share an id, the loopback shortcut in
    /// RemoteSessionService matches, and the work runs in-process after all. See XPSEP.md.
    /// </summary>
    public const string DeviceIdOverrideVariable = "AUTOMATON_DEVICE_ID";

    /// <summary>Optional friendly name to accompany <see cref="DeviceIdOverrideVariable"/>.</summary>
    public const string DeviceNameOverrideVariable = "AUTOMATON_DEVICE_NAME";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// True when this process was launched with a device id override, and so must not
    /// write its identity back to the shared config database.
    /// </summary>
    public static bool HasIdentityOverride =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DeviceIdOverrideVariable));

    /// <summary>
    /// Start of every headless chat host's device id. A host shares its parent's
    /// database, so its chats are the parent's chats, not a second set.
    /// </summary>
    public const string HeadlessHostIdPrefix = "chathost-";

    /// <summary>True when <paramref name="deviceId"/> names a headless chat host.</summary>
    public static bool IsHeadlessHostId(string? deviceId) =>
        !string.IsNullOrEmpty(deviceId) && deviceId.StartsWith(HeadlessHostIdPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The machine's own stored device id, ignoring any per-process override - from a
    /// headless host, the id of the app that owns the database the host shares and
    /// so the chats in it. Null when none has been stored. Never creates one.
    /// </summary>
    public static string? TryReadStoredDeviceId()
    {
        AutomatonDebug.Log("DeviceIdentityService.TryReadStoredDeviceId: Entry");

        try
        {
            var row = ConfigDatabase.Instance.Query(
                "SELECT Value FROM Config WHERE Key = @Key",
                new SqliteParameter("@Key", DeviceIdentityKey))
                .FirstOrDefault();

            if (row?["Value"] is not string json || string.IsNullOrWhiteSpace(json))
            {
                AutomatonDebug.Log("DeviceIdentityService.TryReadStoredDeviceId: Exit - nothing stored");
                return null;
            }

            var identity = JsonSerializer.Deserialize<DeviceIdentity>(json, JsonOptions);
            var deviceId = string.IsNullOrWhiteSpace(identity?.DeviceId) ? null : identity!.DeviceId;
            AutomatonDebug.Log($"DeviceIdentityService.TryReadStoredDeviceId: Exit - {deviceId ?? "<none>"}");
            return deviceId;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"DeviceIdentityService.TryReadStoredDeviceId: Exit - failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Builds the per-process identity from the environment, or returns null when this
    /// process should use the machine-wide stored identity. Never touches the database:
    /// an override is deliberately ephemeral and belongs to this process only.
    /// </summary>
    public static DeviceIdentity? TryGetOverrideIdentity()
    {
        AutomatonDebug.Log("DeviceIdentityService.TryGetOverrideIdentity: Entry");

        var deviceId = Environment.GetEnvironmentVariable(DeviceIdOverrideVariable);
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            AutomatonDebug.Log("DeviceIdentityService.TryGetOverrideIdentity: Exit - no override set");
            return null;
        }

        deviceId = deviceId.Trim();

        var platform = DetectCurrentPlatform();
        var deviceName = Environment.GetEnvironmentVariable(DeviceNameOverrideVariable);
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            var suffix = deviceId.Length <= 8 ? deviceId : deviceId[..8];
            deviceName = $"Chat Host ({suffix})";
        }

        var identity = new DeviceIdentity
        {
            DeviceId = deviceId,
            DeviceName = deviceName.Trim(),
            Platform = platform
        };

        AutomatonDebug.Log($"DeviceIdentityService.TryGetOverrideIdentity: Exit - DeviceId={identity.DeviceId}, DeviceName={identity.DeviceName}, Platform={platform}");
        return identity;
    }

    public DeviceIdentity LoadOrCreate()
    {
        AutomatonDebug.Log("DeviceIdentityService.LoadOrCreate: Entry");

        // Checked before the database so a host process never depends on, or races
        // with, the shared identity row.
        var overrideIdentity = TryGetOverrideIdentity();
        if (overrideIdentity != null)
        {
            AutomatonDebug.Log($"DeviceIdentityService.LoadOrCreate: Exit - using per-process override DeviceId={overrideIdentity.DeviceId}");
            return overrideIdentity;
        }

        try
        {
            var db = ConfigDatabase.Instance;
            var row = db.Query(
                "SELECT Value FROM Config WHERE Key = @Key",
                new SqliteParameter("@Key", DeviceIdentityKey))
                .FirstOrDefault();

            if (row?["Value"] is string json && !string.IsNullOrWhiteSpace(json))
            {
                var identity = JsonSerializer.Deserialize<DeviceIdentity>(json, JsonOptions);
                if (identity != null)
                {
                    if (string.IsNullOrWhiteSpace(identity.DeviceId))
                    {
                        identity.DeviceId = Guid.NewGuid().ToString();
                    }

                    if (string.IsNullOrWhiteSpace(identity.DeviceName))
                    {
                        identity.DeviceName = GetDefaultDeviceName(identity.Platform);
                    }

                    AutomatonDebug.Log($"DeviceIdentityService.LoadOrCreate: Loaded existing identity - DeviceId={identity.DeviceId}, DeviceName={identity.DeviceName}");
                    return identity;
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"DeviceIdentityService.LoadOrCreate: Failed to load identity - {ex.Message}");
        }

        var created = CreateDefault();
        Save(created);
        AutomatonDebug.Log($"DeviceIdentityService.LoadOrCreate: Created new identity - DeviceId={created.DeviceId}, DeviceName={created.DeviceName}");
        return created;
    }

    public void Save(DeviceIdentity identity)
    {
        AutomatonDebug.Log($"DeviceIdentityService.Save: Entry - DeviceId={identity?.DeviceId}");

        if (identity == null)
        {
            AutomatonDebug.LogWarning("DeviceIdentityService.Save: Exit - identity is null, nothing to save");
            return;
        }

        // A process running under an override borrows an identity for its lifetime; it
        // does not own the machine's. Persisting here would overwrite the real device's
        // id with a host's, and the desktop would come back as a different node.
        if (HasIdentityOverride)
        {
            AutomatonDebug.LogWarning($"DeviceIdentityService.Save: Exit - identity override active, refusing to persist DeviceId={identity.DeviceId}");
            return;
        }

        var db = ConfigDatabase.Instance;
        db.Execute(@"
            INSERT OR REPLACE INTO Config (Key, Value, UpdatedAt)
            VALUES (@Key, @Value, @UpdatedAt)",
            new SqliteParameter("@Key", DeviceIdentityKey),
            new SqliteParameter("@Value", JsonSerializer.Serialize(identity, JsonOptions)),
            new SqliteParameter("@UpdatedAt", DateTime.UtcNow.ToString("O")));
        AutomatonDebug.Log("DeviceIdentityService.Save: Exiting");
    }

    public DeviceIdentity CreateDefault()
    {
        AutomatonDebug.Log("DeviceIdentityService.CreateDefault: Entry");
        var platform = DetectCurrentPlatform();
        var result = new DeviceIdentity
        {
            DeviceId = Guid.NewGuid().ToString(),
            DeviceName = GetDefaultDeviceName(platform),
            Platform = platform
        };
        AutomatonDebug.Log($"DeviceIdentityService.CreateDefault: Exiting - DeviceId={result.DeviceId}, Platform={platform}");
        return result;
    }

    public static DevicePlatform DetectCurrentPlatform()
    {
        AutomatonDebug.Log("DeviceIdentityService.DetectCurrentPlatform: Entry");
        DevicePlatform result;
        if (OperatingSystem.IsAndroid())
        {
            result = DevicePlatform.Android;
        }
        else if (Environment.UserInteractive)
        {
            result = DevicePlatform.Desktop;
        }
        else
        {
            result = DevicePlatform.Cli;
        }
        AutomatonDebug.Log($"DeviceIdentityService.DetectCurrentPlatform: Exiting - Platform={result}");
        return result;
    }

    private static string GetDefaultDeviceName(DevicePlatform platform)
    {
        var machineName = string.IsNullOrWhiteSpace(Environment.MachineName)
            ? "Device"
            : Environment.MachineName;

        return platform switch
        {
            DevicePlatform.Android => "Android Device",
            DevicePlatform.Cli => $"CLI on {machineName}",
            _ => machineName
        };
    }
}
