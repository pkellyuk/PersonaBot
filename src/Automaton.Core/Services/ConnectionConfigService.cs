using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Models;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services;

public sealed class ConnectionConfigService
{
    private const string ConnectionConfigKey = "connection_config";

    /// <summary>
    /// Environment variable that gives this process its own connection role instead of
    /// the machine-wide stored one: <c>Master</c>, <c>Slave</c> or <c>None</c>. Without
    /// it, a second Automaton process on this machine reads the desktop's stored
    /// <c>Master</c> mode, tries to bind the same listen port, fails, and never
    /// registers as a peer at all. See XPSEP.md.
    /// </summary>
    public const string ConnectionModeOverrideVariable = "AUTOMATON_CONNECTION_MODE";

    /// <summary>Host a <c>Slave</c> override dials. Defaults to loopback.</summary>
    public const string MasterHostOverrideVariable = "AUTOMATON_MASTER_HOST";

    /// <summary>Port a <c>Slave</c> override dials. Defaults to the stored slave port.</summary>
    public const string MasterPortOverrideVariable = "AUTOMATON_MASTER_PORT";

    private const string DefaultOverrideHost = "127.0.0.1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// True when this process was launched with a connection role override, and so must
    /// not write connection settings back to the shared config database.
    /// </summary>
    public static bool HasConnectionOverride =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionModeOverrideVariable));

    /// <summary>
    /// Applies the per-process role override to a freshly loaded config. Deliberately
    /// leaves <c>Auth.SharedKey</c> alone: a host authenticates against the same master
    /// with the same stored key, so nothing extra has to be configured to pair them.
    /// </summary>
    private static void ApplyOverrides(ConnectionConfig config)
    {
        AutomatonDebug.Log("ConnectionConfigService.ApplyOverrides: Entry");

        if (config == null)
        {
            AutomatonDebug.LogWarning("ConnectionConfigService.ApplyOverrides: Exit - config is null");
            return;
        }

        var rawMode = Environment.GetEnvironmentVariable(ConnectionModeOverrideVariable);
        if (string.IsNullOrWhiteSpace(rawMode))
        {
            AutomatonDebug.Log("ConnectionConfigService.ApplyOverrides: Exit - no override set");
            return;
        }

        if (!Enum.TryParse<ConnectionMode>(rawMode.Trim(), ignoreCase: true, out var mode))
        {
            AutomatonDebug.LogWarning($"ConnectionConfigService.ApplyOverrides: Exit - '{rawMode}' is not a connection mode, keeping stored mode {config.Mode}");
            return;
        }

        config.Mode = mode;
        AutomatonDebug.Log($"ConnectionConfigService.ApplyOverrides: mode overridden to {mode}");

        if (mode != ConnectionMode.Slave)
        {
            AutomatonDebug.Log("ConnectionConfigService.ApplyOverrides: Exit - host/port only apply to Slave");
            return;
        }

        config.Slave ??= new SlaveConnectionSettings();

        // With no explicit host, join the master this machine already talks to: if the
        // desktop is itself a slave, its stored server is where everyone else is, and
        // forcing loopback would dial a port nothing is listening on. Loopback is only
        // the fallback for a machine that has no stored server - which is the case when
        // this machine is the master.
        var host = Environment.GetEnvironmentVariable(MasterHostOverrideVariable);
        if (!string.IsNullOrWhiteSpace(host))
        {
            config.Slave.Server = host.Trim();
        }
        else if (string.IsNullOrWhiteSpace(config.Slave.Server))
        {
            config.Slave.Server = DefaultOverrideHost;
        }

        var rawPort = Environment.GetEnvironmentVariable(MasterPortOverrideVariable);
        if (!string.IsNullOrWhiteSpace(rawPort) && int.TryParse(rawPort.Trim(), out var port) && port > 0 && port <= 65535)
        {
            config.Slave.Port = port;
        }
        else if (!string.IsNullOrWhiteSpace(rawPort))
        {
            AutomatonDebug.LogWarning($"ConnectionConfigService.ApplyOverrides: '{rawPort}' is not a valid port, keeping {config.Slave.Port}");
        }

        AutomatonDebug.Log($"ConnectionConfigService.ApplyOverrides: Exit - slave target {config.Slave.Server}:{config.Slave.Port}");
    }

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
                ApplyOverrides(result);
                AutomatonDebug.Log($"ConnectionConfigService.LoadOrCreate: Exiting - loaded existing config, mode={result.Mode}");
                return result;
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ConnectionConfigService.LoadOrCreate: Failed - {ex.Message}");
        }

        var created = new ConnectionConfig();
        Save(created);
        ApplyOverrides(created);
        AutomatonDebug.Log($"ConnectionConfigService.LoadOrCreate: Exiting - created new config, mode={created.Mode}");
        return created;
    }

    public void Save(ConnectionConfig config)
    {
        AutomatonDebug.Log("ConnectionConfigService.Save: Entry");
        Assertions.AssertNotNull(config, "config");

        // A process running under a role override borrows its connection settings for
        // its lifetime. Persisting here would rewrite the desktop's stored mode - a host
        // started as a slave would leave the desktop configured as a slave too, and on
        // next launch nothing would be listening for anyone.
        if (HasConnectionOverride)
        {
            AutomatonDebug.LogWarning($"ConnectionConfigService.Save: Exit - connection override active, refusing to persist mode={config.Mode}");
            return;
        }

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
