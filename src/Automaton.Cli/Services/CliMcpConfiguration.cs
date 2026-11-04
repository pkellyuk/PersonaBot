using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed class CliMcpConfiguration(IConfigService service, AppConfig? live = null)
{
    internal IReadOnlyList<McpServerConfig> Servers() => (service.LoadOrCreateConfig().McpServers ?? []).Select(CliConfigurationEdit.Clone).ToList();
    internal McpServerConfig Resolve(string name)
    {
        var found = Servers().Where(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return found.Count == 1 ? found[0] : throw new ArgumentException(found.Count == 0 ? $"MCP server '{name}' is not configured." : "MCP server names are ambiguous; repair the configuration first.");
    }

    internal static McpServerConfig Validate(McpServerConfig value)
    {
        var server = CliConfigurationEdit.Clone(value);
        if (!Regex.IsMatch(server.Name ?? "", "^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$")) throw new ArgumentException("MCP names use 1–64 letters/digits/dots/underscores/hyphens, starting with a letter or digit.");
        server.Transport = server.Transport?.ToLowerInvariant() ?? "";
        if (server.Transport is not ("stdio" or "http" or "ws")) throw new ArgumentException("Use MCP transport stdio, http, or ws.");
        if (server.ToolTimeoutSeconds is < 0 or > 3600) throw new ArgumentException("MCP toolTimeoutSeconds must be 0 (120 seconds) or 1–3600.");
        server.Environment ??= []; server.Headers ??= [];
        if (JsonSerializer.SerializeToUtf8Bytes(server).Length > 65536) throw new ArgumentException("An MCP definition is limited to 64 KiB.");
        if (server.Environment.Count > 100 || server.Headers.Count > 32) throw new ArgumentException("Too many MCP environment variables or headers.");
        foreach (var pair in server.Environment)
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.IndexOfAny(['=', '\0']) >= 0 || pair.Value == null || pair.Value.Contains('\0')) throw new ArgumentException("Invalid MCP environment entry.");
        foreach (var pair in server.Headers)
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c)) || pair.Value == null || pair.Value.Any(char.IsControl) ||
                pair.Key.StartsWith("Mcp-", StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Invalid or reserved MCP HTTP header.");
        if (server.Transport == "stdio")
        {
            if (string.IsNullOrWhiteSpace(server.Command) || server.Command.Contains('\0')) throw new ArgumentException("A stdio MCP server needs an executable command.");
            // Require well-formed quotes rather than silently truncating a launch argument.
            Arguments(server.Arguments ?? "");
            if (server.WorkingDirectory != null && (!Path.IsPathFullyQualified(server.WorkingDirectory) || !Directory.Exists(server.WorkingDirectory))) throw new ArgumentException("MCP workingDirectory must be an existing absolute folder.");
        }
        else if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var url) || url.UserInfo.Length != 0 || url.Fragment.Length != 0 ||
            (server.Transport == "http" ? url.Scheme is not ("http" or "https") : url.Scheme is not ("ws" or "wss")))
            throw new ArgumentException("MCP endpoint must have the selected transport's URL scheme, without user information or a fragment.");
        return server;
    }

    internal static IReadOnlyList<string> Arguments(string text)
    {
        var values = new List<string>(); var current = new System.Text.StringBuilder(); var started = false; char quote = '\0';
        foreach (var c in text)
        {
            if (c == '\0') throw new ArgumentException("MCP arguments contain a null character.");
            if (quote != '\0') { if (c == quote) quote = '\0'; else current.Append(c); continue; }
            if (c is '\'' or '"') { quote = c; started = true; }
            else if (char.IsWhiteSpace(c)) { if (started) { values.Add(current.ToString()); current.Clear(); started = false; } }
            else { current.Append(c); started = true; }
        }
        if (quote != '\0') throw new ArgumentException("MCP arguments contain an unmatched quote.");
        if (started) values.Add(current.ToString()); return values;
    }

    internal static async Task<McpServerConfig> ReadFileAsync(string path, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        var bytes = new byte[65537]; var count = 0;
        while (count < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(count), token); if (read == 0) break; count += read;
        }
        if (count > 65536) throw new ArgumentException("An MCP definition is limited to 64 KiB.");
        McpServerConfig server;
        try { server = JsonSerializer.Deserialize<McpServerConfig>(bytes.AsSpan(0, count), new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow }) ?? throw new JsonException(); }
        catch (JsonException ex) { throw new ArgumentException("Invalid MCP definition JSON. Use one McpServerConfig object with named fields.", ex); }
        if (!string.IsNullOrWhiteSpace(server.WorkingDirectory)) server.WorkingDirectory = Path.GetFullPath(server.WorkingDirectory, Path.GetDirectoryName(path)!);
        return Validate(server);
    }

    internal void Set(McpServerConfig definition) => Edit(servers =>
    {
        var validated = Validate(definition);
        var index = servers.FindIndex(item => item.Name.Equals(validated.Name, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) servers[index] = validated; else servers.Add(validated);
    });
    internal void Enabled(string name, bool enabled) => Edit(servers => Find(servers, name).Enabled = enabled);
    internal void Remove(string name) => Edit(servers => servers.Remove(Find(servers, name)));
    private static McpServerConfig Find(List<McpServerConfig> servers, string name)
        => servers.SingleOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"MCP server '{name}' is not configured.");
    private void Edit(Action<List<McpServerConfig>> edit)
    {
        var original = service.LoadOrCreateConfig(); var edited = CliConfigurationEdit.Clone(original); edited.McpServers ??= [];
        if (edited.McpServers.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1)) throw new ArgumentException("MCP server names are ambiguous; repair the configuration first.");
        edit(edited.McpServers);
        if (edited.McpServers.Count > 32) throw new ArgumentException("Configure at most 32 MCP servers.");
        CliConfigurationEdit.Save(service, live ?? original, original, edited);
    }

    internal static object Describe(McpServerConfig server) => new
    {
        server.Name, server.Transport, server.Enabled, server.Command,
        arguments = string.IsNullOrEmpty(server.Arguments) ? null : "[configured]", server.WorkingDirectory,
        url = Uri.TryCreate(server.Url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Path) : null,
        environment = (server.Environment ?? []).Keys.Order().ToArray(), headers = (server.Headers ?? []).Keys.Order().ToArray(), server.ToolTimeoutSeconds
    };
}
