using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Models;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services;

public sealed class DeviceIdentityService
{
    private const string DeviceIdentityKey = "device_identity";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public DeviceIdentity LoadOrCreate()
    {
        AutomatonDebug.Log("DeviceIdentityService.LoadOrCreate: Entry");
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
