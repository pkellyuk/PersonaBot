using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Models;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services;

public sealed class ConnectionConfigService
{
    private const string ConnectionConfigKey = "connection_config";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public ConnectionConfig LoadOrCreate()
    {
        AutomatonDebug.Log("ConnectionConfigService.LoadOrCreate: Entry");
        try
        {
            var db = ConfigDatabase.Instance;
            var row = db.Query(
                "SELECT Value FROM Config WHERE Key = @Key",
                new SqliteParameter("@Key", ConnectionConfigKey))
                .FirstOrDefault();

            if (row?["Value"] is string json && !string.IsNullOrWhiteSpace(json))
            {
                var result = JsonSerializer.Deserialize<ConnectionConfig>(json, JsonOptions) ?? new ConnectionConfig();
                AutomatonDebug.Log("ConnectionConfigService.LoadOrCreate: Exiting - loaded existing config");
                return result;
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ConnectionConfigService.LoadOrCreate: Failed - {ex.Message}");
        }

        var created = new ConnectionConfig();
        Save(created);
        AutomatonDebug.Log("ConnectionConfigService.LoadOrCreate: Exiting - created new config");
        return created;
    }

    public void Save(ConnectionConfig config)
    {
        AutomatonDebug.Log("ConnectionConfigService.Save: Entry");
        Assertions.AssertNotNull(config, "config");
        var db = ConfigDatabase.Instance;
        db.Execute(@"
            INSERT OR REPLACE INTO Config (Key, Value, UpdatedAt)
            VALUES (@Key, @Value, @UpdatedAt)",
            new SqliteParameter("@Key", ConnectionConfigKey),
            new SqliteParameter("@Value", JsonSerializer.Serialize(config, JsonOptions)),
            new SqliteParameter("@UpdatedAt", DateTime.UtcNow.ToString("O")));
        AutomatonDebug.Log("ConnectionConfigService.Save: Exiting");
    }
}
