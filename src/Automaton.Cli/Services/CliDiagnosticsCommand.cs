using System.Runtime.InteropServices;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

internal sealed record CliToolCapability(string Id, string State, string Reason, bool RequiresAllowTool);
internal sealed record CliDiagnosticCheck(string Id, string State, string Detail);

internal sealed record CliDiagnosticsCommand(string Action, string Format = "text", string Mode = "run")
{
    private sealed class ConfigurationInspectionException(string message) : Exception(message);
    internal string Name => Action == "doctor" ? "doctor" : "tools list";
    internal static CliDiagnosticsCommand Parse(string[] args)
    {
        var doctor = args[0] == "doctor";
        if (!doctor && args is not ["tools", "list", ..]) throw new ArgumentException("Use tools list [--mode chat|run] [--format text|json].");
        var result = new CliDiagnosticsCommand(doctor ? "doctor" : "tools"); var seen = new HashSet<string>();
        for (var i = doctor ? 1 : 2; i < args.Length; i++)
        {
            var option = args[i];
            if (!seen.Add(option) || ++i == args.Length) throw new ArgumentException("Diagnostic options need one value and cannot be repeated.");
            result = option switch
            {
                "--format" when args[i] is "text" or "json" => result with { Format = args[i] },
                "--mode" when !doctor && args[i] is "chat" or "run" => result with { Mode = args[i] },
                _ => throw new ArgumentException("Use --format text|json; tools list also accepts --mode chat|run.")
            };
        }
        return result;
    }

    internal static Task<int> DispatchAsync(CliDiagnosticsCommand command, TextWriter output, TextWriter error, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var config = ReadConfiguration(); token.ThrowIfCancellationRequested();
            var profilePrivacy = CliProfilePrivacy.Reason(AutomatonPaths.HomeDirectory);
            var checks = new List<CliDiagnosticCheck>
            {
                new("runtime", "ready", RuntimeInformation.FrameworkDescription + " / " + RuntimeInformation.OSArchitecture),
                new("profile", profilePrivacy == null ? "ready" : "configuration-required", profilePrivacy ?? "Exclusive CLI profile lease acquired; desktop configuration is not used."),
                new("configuration", config == null ? "unconfigured" : "readable", config == null
                    ? "Configure a provider in automaton chat. No database/default configuration was created."
                    : "Read CLI configuration without migrations or writes.")
            };
            var model = CheckModel(config); checks.Add(model);
            var browser = CheckBrowser(); checks.Add(browser);
            var shell = CheckShell(); checks.Add(shell);
            var duplicateMcpNames = (config?.McpServers ?? []).Where(server => server?.Name != null)
                .GroupBy(server => server.Name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1)
                .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var servers = (config?.McpServers ?? []).Take(32).Select(server =>
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var valid = CliMcpConfiguration.Validate(server);
                    if (duplicateMcpNames.Contains(valid.Name)) throw new InvalidDataException("Ambiguous MCP name.");
                    return new CliDiagnosticCheck("mcp:" + Safe(valid.Name), valid.Enabled ? "opt-in" : "disabled",
                        "Definition validated only. Use mcp test NAME to discover tools; no command, arguments, environment, headers or endpoint are printed.");
                }
                catch { return new CliDiagnosticCheck("mcp", "invalid", "Repair this server definition in MCP settings. Secret-bearing values were omitted."); }
            }).ToArray();
            checks.AddRange(servers);
            var tools = Describe(config, command.Mode, browser.State == "configured", shell.State == "configured");
            var exit = command.Action == "doctor" && (model.State != "configured" || profilePrivacy != null) ? 5 : 0;
            object data = command.Action == "doctor"
                ? new { scope = "Local configuration only; no network, provider, browser or MCP execution tests were run.", checks = checks.ToArray(),
                    mcpDefinitionsOmitted = Math.Max(0, (config?.McpServers?.Count ?? 0) - 32) }
                : new { mode = command.Mode, scope = "Registered built-ins; conditional capabilities are evaluated again in the executing chat/run.", tools,
                    mcp = servers, mcpDefinitionsOmitted = Math.Max(0, (config?.McpServers?.Count ?? 0) - 32), mcpDiscovery = "not-run" };
            WriteResult(command, output, error, exit, data); return Task.FromResult(exit);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { WriteResult(command, output, error, 130, message: "Diagnostics cancelled."); return Task.FromResult(130); }
        catch (ConfigurationInspectionException ex)
        { WriteResult(command, output, error, 2, message: ex.Message); return Task.FromResult(2); }
        catch (Exception ex) when (ex is JsonException or SqliteException or ArgumentException)
        { WriteResult(command, output, error, 2, message: "CLI configuration cannot be inspected. Repair configcli.db or restore its backup; no settings were changed."); return Task.FromResult(2); }
    }

    internal static IReadOnlyList<CliToolCapability> Describe(AppConfig? config, string mode, bool browserConfigured, bool defaultShellConfigured = true)
    {
        var cloud = config?.Providers?.Values.Any(provider => provider != null && provider.Enabled && provider.IsCloud) == true;
        var secondOpinion = config?.Providers?.Values.Count(provider => provider != null && provider.Enabled) >= 2;
        return CliToolCatalog.Builtins.OrderBy(tool => tool.Id, StringComparer.Ordinal).Select(tool =>
        {
            var state = "available"; var reason = "Registered built-in; working folder, arguments and permission checks apply.";
            if (tool.Id == "report_outcome") { state = "unavailable"; reason = "Reserved for Director workers; CLI chats/runs do not host that role."; }
            else if (mode == "run" && !CliToolCatalog.SupportsRun(tool.Id)) { state = "unavailable"; reason = "Requires a persistent interactive host; withheld and execution-guarded in run mode."; }
            else if (tool.Id == "question" && mode == "run") { state = "input-required"; reason = "Stops with exit 4 and saves resumable work; run cannot answer an interactive question."; }
            else if (tool.Id == "background_worker") { state = cloud ? "conditional" : "configuration-required"; reason = "Requires an eligible saved cloud-model parent and the interactive worker host. The selected chat decides eligibility."; }
            else if (tool.Id == "get_second_opinion") { state = secondOpinion ? "conditional" : "configuration-required"; reason = "Requires another enabled supported provider with a usable model; credentials and connectivity are not tested."; }
            else if (tool.Id.StartsWith("webview_", StringComparison.Ordinal)) { state = browserConfigured ? "conditional" : "configuration-required"; reason = browserConfigured ? "Browser executable found; use browser test for launch/evaluation acceptance." : "Configure an installed browser; use browser doctor. Nothing is downloaded automatically."; }
            else if (tool.Id.StartsWith("process_", StringComparison.Ordinal)) { state = "conditional"; reason = "Requires a background job owned by this interactive CLI process."; }
            else if (tool.Id == "shell")
            {
                state = defaultShellConfigured ? "available" : "configuration-required";
                reason = defaultShellConfigured
                    ? "Default shell executable found; not launched. Background jobs require chat mode. Explicit tool permission does not provide OS isolation."
                    : "Default shell executable is missing. Supply an installed shell explicitly in tool arguments; background jobs still require chat mode.";
            }
            else if (tool.Id == "csharp_script") reason = "Runs unrestricted .NET in an owned worker process; permission is not OS isolation. Turn/host cancellation still applies.";
            else if (tool.Id == "calendar_control") reason = "Management operations supported. run_now/stop_run require the interactive scheduler host.";
            else if (tool.Id.StartsWith("goal_", StringComparison.Ordinal) || tool.Id is "set_goals" or "get_goals" or "update_goals" or "delete_goals")
            { state = "conditional"; reason = "Requires the exact project/working-folder context and applicable goal proof/review gates."; }
            else if (tool.Id is "conversation_summaries" or "get_conversation" or "task_list") { state = "conditional"; reason = "Requires the selected saved conversation/context; per-turn schemas may withhold it."; }
            return new CliToolCapability(tool.Id, state, reason, mode == "run" && tool.Id != "question" && CliToolCatalog.SupportsRun(tool.Id));
        }).ToArray();
    }

    private static AppConfig? ReadConfiguration()
    {
        var path = Path.Combine(AutomatonPaths.HomeDirectory, CliDatabaseBootstrap.DatabaseFileName);
        if (!File.Exists(path)) return null;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2 }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT length(CAST(Value AS BLOB)) FROM Config WHERE Key='app_config'";
        var length = command.ExecuteScalar(); if (length == null || length is DBNull) return null;
        if (Convert.ToInt64(length) > 4 * 1024 * 1024) throw new ConfigurationInspectionException("Configuration exceeds the 4 MiB diagnostic read allowance. Runtime settings were not changed.");
        command.CommandText = "SELECT Value FROM Config WHERE Key='app_config'";
        var config = JsonSerializer.Deserialize<AppConfig>((string)command.ExecuteScalar()!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true, MaxDepth = 64 });
        if (config?.Llm == null || config.Providers == null) throw new ConfigurationInspectionException("CLI configuration needs non-null Llm and Providers sections. No settings were changed.");
        return config;
    }

    internal static CliDiagnosticCheck CheckModel(AppConfig? config)
    {
        if (config == null) return new("model", "unconfigured", "Configure an enabled provider and model in automaton chat.");
        try
        {
            var selection = CliModelSelection.Resolve(config, null, null, null); var provider = selection.Provider;
            if (!(provider.Type?.ToLowerInvariant() == "mock" || Automaton.Core.Models.ProviderTypes.IsOpenAIHttp(provider.Type)))
                return new("model", "unsupported", "The selected provider type is not supported by the CLI provider factory.");
            if (provider.Type?.ToLowerInvariant() != "mock" && (!Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
                return new("model", "invalid", "The selected provider needs an absolute HTTP(S) base URL. Endpoint and credentials were omitted.");
            return new("model", "configured", Safe(selection.ProviderKey) + " / " + Safe(selection.ModelId) + ": local selection/limits valid; authentication and model execution were not tested.");
        }
        catch { return new("model", "unconfigured", "Configure an enabled provider, usable model and positive token limits in automaton chat."); }
    }

    internal static CliDiagnosticCheck CheckBrowser()
    {
        try
        {
            var config = CliBrowserConfiguration.Resolve();
            return new("browser", "configured", config.SandboxDisabled
                ? "Executable found; sandbox is explicitly disabled. Browser was not launched."
                : "Executable found; sandbox remains enabled. Browser was not launched.");
        }
        catch { return new("browser", "optional-unavailable", "Install/configure Chrome, Chromium or Edge, then use browser doctor/test. No download or launch was attempted."); }
    }
    internal static CliDiagnosticCheck CheckShell(Func<string, bool>? exists = null)
    {
        var path = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe") : "/bin/bash";
        return (exists ?? File.Exists)(path)
            ? new("shell", "configured", "Default shell executable found; no command was launched.")
            : new("shell", "optional-unavailable", "Default shell executable is missing. The shell tool needs an explicit installed shell in its arguments.");
    }
    private static string Safe(string value) => Pages.SearchPage.Clean(value, 128);
    internal static void WriteResult(CliDiagnosticsCommand command, TextWriter output, TextWriter error, int exitCode, object? data = null, string? message = null)
    {
        if (command.Format == "json") output.WriteLine(JsonSerializer.Serialize(new { version = 1, command = command.Name, exitCode, data, error = message }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        else if (message != null) error.WriteLine(message);
        else
        {
            output.WriteLine(command.Name + " — " + (command.Action == "tools" ? command.Mode + " capabilities" : "local configuration checks"));
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            if (document.RootElement.TryGetProperty("tools", out var tools))
            {
                foreach (var tool in tools.EnumerateArray()) output.WriteLine($"{tool.GetProperty("id").GetString()} [{tool.GetProperty("state").GetString()}] {tool.GetProperty("reason").GetString()}" + (tool.GetProperty("requiresAllowTool").GetBoolean() ? " Requires --allow-tool." : ""));
                foreach (var server in document.RootElement.GetProperty("mcp").EnumerateArray())
                    output.WriteLine($"{server.GetProperty("id").GetString()} [{server.GetProperty("state").GetString()}] {server.GetProperty("detail").GetString()}");
            }
            else foreach (var check in document.RootElement.GetProperty("checks").EnumerateArray())
                output.WriteLine($"{check.GetProperty("id").GetString()} [{check.GetProperty("state").GetString()}] {check.GetProperty("detail").GetString()}");
            output.WriteLine("No network/model/browser/MCP execution tests were run; permissions are still enforced at execution.");
        }
    }
}
