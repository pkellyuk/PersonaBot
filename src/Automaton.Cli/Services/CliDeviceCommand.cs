using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Cli.Services;

internal sealed record CliDeviceCommand(string Action, string? DeviceId = null, bool Check = false, string Format = "text", int TimeoutSeconds = 20, string? ChatId = null)
{
    internal bool Interactive => Action == "connect" && !Check;
    internal static CliDeviceCommand Parse(string[] args)
    {
        if (args.Length < 2 || args[1] is not ("status" or "list" or "connect"))
            throw new ArgumentException("Use devices status, devices list, or devices connect DEVICE_ID [--chat CHAT_ID | --check].");
        var result = new CliDeviceCommand(args[1]); var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Length; i++)
        {
            var option = args[i];
            if (result.Action == "connect" && !option.StartsWith('-') && result.DeviceId == null)
            {
                if (!CliDeviceInspector.Identity(option)) throw new ArgumentException("Use an exact device ID of 1–128 characters without surrounding whitespace or controls.");
                result = result with { DeviceId = option }; continue;
            }
            if (!seen.Add(option)) throw new ArgumentException("Device options cannot be repeated.");
            if (option == "--check" && result.Action == "connect") { result = result with { Check = true }; continue; }
            if (++i == args.Length) throw new ArgumentException("Device options require a value.");
            result = option switch
            {
                "--format" when args[i] is "text" or "json" => result with { Format = args[i] },
                "--timeout" when result.Action != "status" && int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 1 and <= 120 => result with { TimeoutSeconds = seconds },
                "--chat" when result.Action == "connect" && !args[i].StartsWith('-') && CliDeviceInspector.Identity(args[i], 2048) => result with { ChatId = args[i] },
                _ => throw new ArgumentException("Use --format text|json for inspection, --chat CHAT_ID for interactive connect, and --timeout 1..120 for network operations.")
            };
        }
        if (result.Action == "connect" && result.DeviceId == null)
            throw new ArgumentException("devices connect requires an exact DEVICE_ID.");
        if (result.ChatId != null && result.Check || result.Interactive && seen.Contains("--format"))
            throw new ArgumentException("Interactive connect uses the terminal UI; --chat cannot be combined with --check and --format is for inspection only.");
        return result;
    }

    internal static async Task<int> DispatchAsync(CliDeviceCommand command, TextWriter output, TextWriter error, CancellationToken token)
    {
        object? data = null; string? message = null; var exit = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            var connection = CliDeviceConnection.Read();
            if (command.Action == "status")
            {
                data = new { configured = connection.Configured, mode = connection.Mode.ToString(), overridden = connection.Overridden,
                    relayConfigured = connection.Endpoint != null, pairingKeyConfigured = !string.IsNullOrWhiteSpace(connection.SharedKey),
                    trust = connection.Pin == null ? "accepts the relay certificate (unpinned, as the desktop does)" : "endpoint SHA-256 pin",
                    scope = "Stored/effective CLI configuration only; no connection attempt or running-process status. Endpoint and credentials omitted." };
            }
            else
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(command.TimeoutSeconds));
                CliDeviceInspection inspection;
                try
                {
                    await using var client = new CliDeviceInspector();
                    inspection = await client.InspectAsync(connection, command.DeviceId, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
                { throw new TimeoutException(); }
                data = new { status = "verified", inspection.MasterDeviceId, inspection.TargetDeviceId,
                    devices = inspection.Devices.Select(device => new { id = device.DeviceId, name = device.DeviceName, platform = device.Platform,
                        role = device.Role, status = device.Status, capabilities = device.Capabilities }).ToArray(),
                    projects = inspection.Projects, chats = inspection.Chats,
                    scope = "One-shot read-only inspection; connection closed. No model, command, tool, chat mutation or inbound hosting. No non-selected peer requests." };
            }
        }
        catch (OperationCanceledException) { exit = 130; message = "Device inspection cancelled."; }
        catch (TimeoutException) { exit = 124; message = "Device inspection timed out; no peer mutation was requested."; }
        catch (ArgumentException) { exit = 2; message = "Invalid CLI connection configuration or override. Review hostname/port, pairing key and endpoint-scoped pin in Settings; private values omitted."; }
        catch (CliDeviceUnavailableException ex) { exit = 5; message = ex.Message; }
        catch (WebSocketException) { exit = 5; message = "Relay connection unavailable or certificate validation failed. Check the configured endpoint, pairing and trust; private diagnostics omitted."; }
        catch (Exception) { exit = 1; message = "Device inspection failed or a remote payload exceeded validation limits. Private configuration and remote payloads omitted."; }
        WriteResult(command, output, error, exit, data, message); return exit;
    }

    internal static void WriteResult(CliDeviceCommand command, TextWriter output, TextWriter error, int exit, object? data = null, string? message = null)
    {
        if (command.Format == "json") output.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, command = "devices " + command.Action, exitCode = exit, data, error = message }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        else if (message != null) error.WriteLine(Pages.SearchPage.Clean(message, 4096));
        else output.WriteLine(Pages.SearchPage.Clean(JsonSerializer.Serialize(data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }), 100000));
    }
}
