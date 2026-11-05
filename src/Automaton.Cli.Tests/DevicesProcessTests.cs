using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed partial class ProfileProcessTests
{
    private async Task<ProcessResult> RunDevices(params string[] args)
        => await RunDevicesWithWatchdog(TimeSpan.FromSeconds(12), args);

    private async Task<ProcessResult> RunDevicesWithWatchdog(TimeSpan watchdog, params string[] args)
    {
        using var child = Start(Profile, null, args, new Dictionary<string, string>
        {
            [ConnectionConfigService.ConnectionModeOverrideVariable] = "",
            [ConnectionConfigService.MasterHostOverrideVariable] = "",
            [ConnectionConfigService.MasterPortOverrideVariable] = ""
        });
        return await child.Complete(watchdog);
    }

    private void SeedDevices(DeviceRelayFixture relay, string? key = null, string? pin = null)
    {
        using var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db"));
        var config = new ConnectionConfig { Mode = ConnectionMode.Slave, Auth = new() { SharedKey = key ?? DeviceRelayFixture.Key }, Slave = new() { Server = relay.Endpoint.Host, Port = relay.Endpoint.Port } };
        database.Execute("INSERT INTO Config (Key,Value,UpdatedAt) VALUES ('connection_config',@json,'fixture')", new SqliteParameter("@json", JsonSerializer.Serialize(config)));
        database.Execute("INSERT INTO Config (Key,Value,UpdatedAt) VALUES ('device_identity',@json,'fixture')", new SqliteParameter("@json", """{"deviceId":"stored-identity-must-not-be-used","deviceName":"preserve"}"""));
        database.Execute("INSERT INTO Settings (Key,Value,UpdatedAt) VALUES (@key,@pin,'fixture')",
            new SqliteParameter("@key", "cli_relay_certificate_pin:" + CliRelayCertificatePolicy.Endpoint(relay.Endpoint)), new SqliteParameter("@pin", pin ?? relay.Pin));
        database.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
    }

    [Fact]
    public async Task Devices_executable_status_is_cold_and_disabled_network_commands_create_no_database()
    {
        var status = await RunDevices("devices", "status", "--format", "json"); Assert.Equal(0, status.Exit); Assert.Empty(status.Error);
        Assert.False(Json(status.Output).GetProperty("data").GetProperty("configured").GetBoolean());
        Assert.Equal("None", Json(status.Output).GetProperty("data").GetProperty("mode").GetString());
        Assert.Equal(5, (await RunDevices("devices", "list", "--format", "json")).Exit);
        Assert.Equal(5, (await RunDevices("devices", "connect", "fixture-peer", "--check", "--format", "json")).Exit);
        Assert.False(File.Exists(Path.Combine(Profile, "configcli.db"))); Assert.False(File.Exists(Path.Combine(Profile, "config.db")));
    }

    [Fact]
    public async Task Devices_executable_status_is_redacted_and_does_not_contact_the_configured_relay()
    {
        await using var relay = await DeviceRelayFixture.Start(); SeedDevices(relay);
        var bytes = ReadModelsDatabase();
        var status = await RunDevices("devices", "status", "--format", "json");
        Assert.Equal(0, status.Exit); Assert.Empty(relay.Received);
        Assert.DoesNotContain(DeviceRelayFixture.Key, status.Output); Assert.DoesNotContain(relay.Endpoint.Host, status.Output);
        Assert.DoesNotContain(relay.Pin, status.Output); Assert.Equal(bytes, ReadModelsDatabase());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Devices_executable_inspection_is_authenticated_ephemeral_read_only_and_exactly_routed(bool check)
    {
        await using var relay = await DeviceRelayFixture.Start(async (fixture, socket, client, token) =>
        {
            if (!check) return;
            var request = (await fixture.Read(socket, token))!;
            Assert.Equal("fixture-peer", request.TargetDeviceId);
            await DeviceRelayFixture.Send(socket, DeviceRelayFixture.Tree(client, request), token);
        });
        SeedDevices(relay); var bytes = ReadModelsDatabase();
        var result = await RunDevices(check ? ["devices", "connect", "fixture-peer", "--check", "--format", "json"] : ["devices", "list", "--format", "json"]);
        Assert.True(result.Exit == 0, result.Output + result.Error); Assert.Empty(result.Error);
        var data = Json(result.Output).GetProperty("data"); Assert.Equal("verified", data.GetProperty("status").GetString());
        Assert.Equal(check ? 1 : 3, data.GetProperty("devices").GetArrayLength());
        Assert.DoesNotContain(DeviceRelayFixture.Key, result.Output); Assert.DoesNotContain("private path", result.Output); Assert.DoesNotContain("private name", result.Output);
        Assert.Equal(bytes, ReadModelsDatabase());
        Assert.All(relay.Received, message => Assert.NotEqual("stored-identity-must-not-be-used", message.SourceDeviceId));
        Assert.Equal(check ? 1 : 0, relay.Received.Count(message => message.Type == ConnectionMessageTypes.GetTree));
        Assert.DoesNotContain(relay.Received, message => message.TargetDeviceId == "fixture-other");
    }

    [Theory]
    [InlineData("wrong-key", 5)]
    [InlineData("wrong-pin", 5)]
    [InlineData("missing-peer", 5)]
    [InlineData("timeout", 124)]
    public async Task Devices_executable_failures_are_bounded_redacted_and_release_the_profile(string kind, int expected)
    {
        await using var relay = await DeviceRelayFixture.Start();
        SeedDevices(relay, key: kind == "wrong-key" ? "wrong-key" : null, pin: kind == "wrong-pin" ? new string('0', 64) : null);
        var id = kind == "missing-peer" ? "missing-peer" : "fixture-peer";
        // Refusal tests must reach the TLS/authentication decision even on a cold,
        // loaded CI host. Keep the deliberately stalled request's deadline short.
        var result = await RunDevicesWithWatchdog(TimeSpan.FromSeconds(45),
            "devices", "connect", id, "--check", "--timeout", kind == "timeout" ? "1" : "30", "--format", "json");
        Assert.True(result.Exit == expected, result.Output + result.Error); Assert.Empty(result.Error);
        Assert.DoesNotContain(DeviceRelayFixture.Key, result.Output); Assert.DoesNotContain(relay.Endpoint.Host, result.Output);
        Assert.Equal(0, (await RunDevices("devices", "status", "--format", "json")).Exit);
        if (kind is "wrong-key" or "wrong-pin" or "missing-peer") Assert.DoesNotContain(relay.Received, message => message.Type == ConnectionMessageTypes.GetTree);
    }

    [Fact]
    public async Task Devices_executable_reports_profile_ownership_without_connecting()
    {
        await using var relay = await DeviceRelayFixture.Start(); SeedDevices(relay); using var lease = CliProfileSession.Acquire(Profile);
        var result = await RunDevices("devices", "list", "--format", "json");
        Assert.Equal(75, result.Exit); Assert.Equal(75, Json(result.Output).GetProperty("exitCode").GetInt32()); Assert.Empty(result.Error); Assert.Empty(relay.Received);
    }
}
