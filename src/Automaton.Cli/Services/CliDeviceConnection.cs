using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

/// <summary>Cold connection settings: no schema migration, default save or persistent identity creation.</summary>
internal sealed record CliDeviceConnection(bool Configured, ConnectionMode Mode, Uri? Endpoint, string? SharedKey, string? Pin, bool Overridden)
{
    internal static CliDeviceConnection Read()
    {
        var config = new ConnectionConfig(); var configured = false; string? pin = null;
        var path = Path.Combine(AutomatonPaths.HomeDirectory, CliDatabaseBootstrap.DatabaseFileName);
        using var connection = File.Exists(path) ? new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2 }.ToString()) : null;
        connection?.Open();
        if (connection != null)
        {
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT length(CAST(Value AS BLOB)) FROM Config WHERE Key='connection_config'";
            var length = query.ExecuteScalar();
            if (length != null && length is not DBNull)
            {
                if (Convert.ToInt64(length) > CliConfigStore.MaximumBytes) throw new ArgumentException("Connection configuration exceeds the command read allowance.");
                query.CommandText = "SELECT Value FROM Config WHERE Key='connection_config'";
                var raw = CliConfigStore.Parse((string)query.ExecuteScalar()!);
                try
                {
                    config = raw.Deserialize<ConnectionConfig>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() } })
                        ?? throw new ArgumentException("Connection configuration is empty.");
                }
                catch (JsonException) { throw new ArgumentException("Connection configuration contains invalid field types."); }
                configured = true;
            }
        }
        if (!Enum.IsDefined(config.Mode) || config.Auth == null || config.Master == null || config.Slave == null)
            throw new ArgumentException("Repair the CLI connection mode/auth/master/slave sections in Settings.");
        var overrideMode = Environment.GetEnvironmentVariable(ConnectionConfigService.ConnectionModeOverrideVariable);
        var overridden = !string.IsNullOrWhiteSpace(overrideMode);
        if (overridden)
        {
            if (!Enum.TryParse<ConnectionMode>(overrideMode!.Trim(), true, out var mode) || !Enum.IsDefined(mode))
                throw new ArgumentException("AUTOMATON_CONNECTION_MODE must be None, Master or Slave.");
            config.Mode = mode;
            if (mode == ConnectionMode.Slave)
            {
                var host = Environment.GetEnvironmentVariable(ConnectionConfigService.MasterHostOverrideVariable);
                if (!string.IsNullOrWhiteSpace(host)) config.Slave.Server = host.Trim();
                else if (string.IsNullOrWhiteSpace(config.Slave.Server)) config.Slave.Server = "127.0.0.1";
                var port = Environment.GetEnvironmentVariable(ConnectionConfigService.MasterPortOverrideVariable);
                if (!string.IsNullOrWhiteSpace(port))
                {
                    if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 65535)
                        throw new ArgumentException("AUTOMATON_MASTER_PORT must be 1..65535.");
                    config.Slave.Port = number;
                }
            }
        }
        Uri? endpoint = null;
        if (config.Mode != ConnectionMode.None)
        {
            var server = config.Mode == ConnectionMode.Slave ? config.Slave.Server : "127.0.0.1";
            var port = config.Mode == ConnectionMode.Slave ? config.Slave.Port : config.Master.ListenPort;
            var authority = CliRelayCertificatePolicy.TryEndpoint(server, port.ToString(CultureInfo.InvariantCulture));
            if (authority == null) throw new ArgumentException("Configure a valid relay hostname and port in Settings.");
            endpoint = new Uri(authority + "/ws");
            if (connection != null)
            {
                using var query = connection.CreateCommand(); query.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Settings'";
                if (Convert.ToInt64(query.ExecuteScalar()) > 0)
                {
                    query.CommandText = "SELECT Value FROM Settings WHERE Key=@key";
                    query.Parameters.AddWithValue("@key", "cli_relay_certificate_pin:" + authority);
                    var value = query.ExecuteScalar();
                    if (value is string text) pin = CliRelayCertificatePolicy.Normalize(text);
                    else if (value != null && value is not DBNull) throw new ArgumentException("The stored relay pin must be text.");
                }
            }
        }
        if (config.Auth.SharedKey?.Length > 16384) throw new ArgumentException("Connection pairing key exceeds the command allowance.");
        return new(configured, config.Mode, endpoint, config.Auth.SharedKey, pin, overridden);
    }
}
