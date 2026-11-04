using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class McpConfigurationTests
{
    [Fact]
    public void MCP_edits_preserve_provider_credentials_other_settings_and_concurrent_non_MCP_edits()
    {
        var config = CliConfigurationEditTests.Configuration(); config.McpServers = [];
        var store = new Store(config); var live = CliConfigurationEdit.Clone(config); var service = new CliMcpConfiguration(store, live);
        store.BeforeRead = count => { if (count == 2) store.Current.Theme = "Concurrent theme"; };
        service.Set(new() { Name = "tools", Command = "dotnet" });
        Assert.Equal("Concurrent theme", store.Current.Theme); Assert.Equal("Concurrent theme", live.Theme);
        CliConfigurationEditTests.Equivalent(config.Providers, store.Current.Providers);
        Assert.Equal(config.PermissionOverride, store.Current.PermissionOverride);
        service.Enabled("TOOLS", false); Assert.False(service.Resolve("tools").Enabled);
        service.Remove("tools"); Assert.Empty(service.Servers());
    }

    [Fact]
    public void Readable_configuration_redacts_credentials_arguments_and_URL_queries()
    {
        var server = new McpServerConfig { Name = "tools", Transport = "http", Url = "https://example.invalid/mcp?token=secret-query", Arguments = "--token secret-argument",
            Environment = new() { ["API_TOKEN"] = "secret-environment" }, Headers = new() { ["Authorization"] = "secret-header" } };
        var json = JsonSerializer.Serialize(CliMcpConfiguration.Describe(server));
        Assert.DoesNotContain("secret-", json); Assert.Contains("API_TOKEN", json); Assert.Contains("Authorization", json);
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("url")]
    [InlineData("header")]
    [InlineData("quote")]
    [InlineData("timeout")]
    [InlineData("folder")]
    public void Invalid_MCP_definitions_do_not_modify_live_configuration(string mutation)
    {
        var store = new Store(new() { McpServers = [] }); var service = new CliMcpConfiguration(store);
        var server = new McpServerConfig { Name = "tools", Command = "dotnet" };
        switch (mutation)
        {
            case "transport": server.Transport = "unknown"; break;
            case "url": server.Transport = "http"; server.Url = "https://user:password@example.invalid/mcp"; break;
            case "header": server.Headers["Mcp-Method"] = "other"; break;
            case "quote": server.Arguments = "\"unterminated"; break;
            case "timeout": server.ToolTimeoutSeconds = 3601; break;
            case "folder": server.WorkingDirectory = "relative"; break;
        }
        Assert.Throws<ArgumentException>(() => service.Set(server)); Assert.Equal(0, store.Writes);
    }

    [Fact]
    public void CLI_MCP_arguments_preserve_empty_quoted_values_spaces_and_windows_paths()
        => Assert.Equal(new[] { "--token", "", "C:\\My Files\\server.dll", "a b" }, CliMcpConfiguration.Arguments("--token \"\" \"C:\\My Files\\server.dll\" 'a b'"));

    [Theory]
    [InlineData("mcp")]
    [InlineData("mcp", "set")]
    [InlineData("mcp", "remove", "tools")]
    [InlineData("mcp", "list", "--yes")]
    [InlineData("mcp", "test", "tools", "--timeout", "0")]
    [InlineData("run", "Prompt", "--mcp", "tools", "--mcp", "TOOLS")]
    [InlineData("chat", "--mcp", "tools", "--mcp", "TOOLS")]
    public void Invalid_MCP_arguments_are_rejected_before_startup(params string[] args) => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));

    [Fact]
    public void Chat_and_batch_opt_in_names_are_repeatable_and_exact_tool_ids_accept_hyphens()
    {
        Assert.Equal(new[] { "one", "two" }, CliCommandLine.Parse(["chat", "--mcp", "one", "--mcp", "two"]).McpServers);
        var batch = CliCommandLine.Parse(["run", "Prompt", "--mcp", "one", "--mcp", "two", "--allow-tool", "mcp_one_some-tool"]);
        Assert.Equal(new[] { "one", "two" }, batch.McpServers); Assert.Contains("mcp_one_some-tool", batch.AllowedTools);
        Assert.Contains("mcp", CliCommandLine.Completion("bash"));
    }

    internal sealed class Store(AppConfig current) : IConfigService
    {
        internal AppConfig Current = CliConfigurationEdit.Clone(current);
        internal int Writes, Reads;
        internal Action<int>? BeforeRead;
        public AppConfig LoadConfig(string? directory = null) { BeforeRead?.Invoke(++Reads); return CliConfigurationEdit.Clone(Current); }
        public AppConfig LoadOrCreateConfig(string? directory = null) => LoadConfig();
        public void SaveConfig(AppConfig config, string? directory = null) { Current = CliConfigurationEdit.Clone(config); Writes++; }
        public string GetConfigPath() => "test";
        public string GetCachedConfigPath() => "test";
    }
}
