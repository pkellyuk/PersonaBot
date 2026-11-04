using System.Globalization;
using System.Text.Json;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed record CliMcpCommand(string Action, string? Name, string? File, string Format, int TimeoutSeconds = 30)
{
    internal static CliMcpCommand Parse(string[] args)
    {
        if (args.Length < 2 || args[1] is not ("list" or "status" or "show" or "set" or "enable" or "disable" or "remove" or "test")) throw new ArgumentException("Use mcp list, status, show, set, enable, disable, remove or test. See --help.");
        var action = args[1]; string? name = null, file = null; var format = "text"; var timeout = 30; var yes = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Length; i++)
        {
            var key = args[i];
            if (!key.StartsWith('-')) { if (name != null || action is "list" or "status" or "set") throw new ArgumentException("Unexpected MCP positional argument."); name = key; continue; }
            if (!seen.Add(key)) throw new ArgumentException($"{key} was specified twice.");
            if (key == "--yes" && action == "remove") { yes = true; continue; }
            if (key != "--format" && !(key == "--file" && action == "set") && !(key == "--timeout" && action == "test")) throw new ArgumentException($"Unknown option '{key}' for mcp {action}.");
            if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i])) throw new ArgumentException($"{key} requires a value.");
            if (key == "--format") format = args[i];
            else if (key == "--file") file = Path.GetFullPath(args[i]);
            else if (!int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out timeout) || timeout is < 1 or > 300) throw new ArgumentException("MCP test --timeout must be 1–300 seconds.");
        }
        if (format is not ("text" or "json")) throw new ArgumentException("Use --format text or json.");
        if (action == "set" && file == null || action is not ("list" or "status" or "set") && string.IsNullOrWhiteSpace(name)) throw new ArgumentException("mcp set requires --file PATH; other server actions require one name.");
        if (action == "remove" && !yes) throw new ArgumentException("mcp remove requires --yes to confirm removing that server configuration.");
        return new(action, name, file, format, timeout);
    }

    internal static async Task<int> DispatchAsync(CliMcpCommand command, TextWriter output, TextWriter error, CancellationToken token)
    {
        var config = new CliMcpConfiguration(new ConfigService());
        object? data = null; string? message = null; var exit = 0;
        try
        {
            switch (command.Action)
            {
                case "list": case "status": data = config.Servers().Select(server => new { scope = "this-process", configuration = CliMcpConfiguration.Describe(server), state = "not-connected", tools = Array.Empty<string>() }).ToArray(); break;
                case "show": data = CliMcpConfiguration.Describe(config.Resolve(command.Name!)); break;
                case "set":
                    var definition = await CliMcpConfiguration.ReadFileAsync(command.File!, token); config.Set(definition); data = CliMcpConfiguration.Describe(definition); break;
                case "enable": case "disable": config.Enabled(command.Name!, command.Action == "enable"); data = CliMcpConfiguration.Describe(config.Resolve(command.Name!)); break;
                case "remove": config.Remove(command.Name!); data = new { removed = command.Name }; break;
                case "test":
                    var server = config.Resolve(command.Name!); server.Enabled = true; // Explicit diagnostic, never an implicit startup policy change.
                    await using (var host = new CliMcpHost(new ToolRegistry())) data = await host.ConnectAsync(server, token, TimeSpan.FromSeconds(command.TimeoutSeconds));
                    break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { exit = 130; message = "MCP command cancelled."; }
        catch (TimeoutException ex) { exit = 124; message = ex.Message; }
        catch (ArgumentException ex) { exit = 2; message = ex.Message; }
        catch (Exception ex) { exit = 1; message = ex.Message; }
        WriteResult(command, output, error, exit, data, message);
        return exit;
    }

    internal static void WriteResult(CliMcpCommand command, TextWriter output, TextWriter error, int exitCode, object? data = null, string? message = null)
    {
        if (command.Format == "json") output.WriteLine(JsonSerializer.Serialize(new { version = 1, command = "mcp " + command.Action, exitCode, data, error = message }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        else if (message != null) error.WriteLine(message);
        else output.WriteLine(Pages.SearchPage.Clean(JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }), 100000));
    }
}
