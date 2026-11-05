using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class McpHostTests
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "mcp-host", Guid.NewGuid().ToString("N"))).FullName;

    [Theory]
    [InlineData("modern", "2026-07-28")]
    [InlineData("legacy", "2025-06-18")]
    [InlineData("legacy-silent", "2025-06-18")]
    public async Task Real_stdio_server_discovers_executes_with_permission_and_is_reaped(string mode, string protocol)
    {
        var registry = new ToolRegistry();
        await using (var host = new CliMcpHost(registry))
        {
            var status = await host.ConnectAsync(McpFixtures.Stdio(_folder, mode), default);
            Assert.Equal(protocol, status.Protocol); Assert.Equal("mcp_fixture_echo", Assert.Single(status.Tools));
            var tool = (await registry.GetToolAsync("mcp_fixture_echo"))!;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tool.ExecuteAsync("{}", new()));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tool.ExecuteAsync("{}", new() { AskPermissionCallback = _ => throw new UnauthorizedAccessException("Denied") }));
            var approvals = 0;
            var result = await tool.ExecuteAsync("{\"text\":\"α+😀\",\"api_token\":\"secret-runtime\"}", new() { AskPermissionCallback = request =>
            { approvals++; Assert.Equal("mcp", request.Permission); Assert.Contains(request.Patterns, item => item.StartsWith("Arguments:", StringComparison.Ordinal)); Assert.DoesNotContain("secret-runtime", string.Join(" ", request.Patterns)); return Task.CompletedTask; } });
            Assert.Equal("α+😀", result.Output); Assert.Equal(1, approvals);
        }
        Assert.Empty(await registry.GetToolIdsAsync()); McpFixtures.AssertExited(_folder);
        Assert.Single(McpFixtures.Records(_folder), item => item.GetProperty("method").GetString() == "tools/call");
    }

    [Fact]
    public async Task Configured_but_disabled_servers_are_never_launched()
    {
        var config = McpFixtures.Stdio(_folder); config.Enabled = false;
        await using var host = new CliMcpHost(new ToolRegistry());
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ConnectAsync(config, default));
        Assert.False(File.Exists(Path.Combine(_folder, "fixture.log")));
    }

    [Theory]
    [InlineData("hang")]
    [InlineData("close-after-call")]
    public async Task A_dispatched_call_is_never_replayed_after_timeout_or_connection_loss(string mode)
    {
        var registry = new ToolRegistry();
        await using (var host = new CliMcpHost(registry))
        {
            await host.ConnectAsync(McpFixtures.Stdio(_folder, mode), default);
            var tool = (await registry.GetToolAsync("mcp_fixture_echo"))!;
            if (mode == "hang") await Assert.ThrowsAsync<TimeoutException>(() => tool.ExecuteAsync("{}", new() { AskPermissionCallback = _ => Task.CompletedTask }).WaitAsync(TimeSpan.FromSeconds(6)));
            else await Assert.ThrowsAsync<IOException>(() => tool.ExecuteAsync("{}", new() { AskPermissionCallback = _ => Task.CompletedTask }).WaitAsync(TimeSpan.FromSeconds(6)));
            Assert.Equal("unavailable", Assert.Single(host.Statuses()).State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync("{}", new() { AskPermissionCallback = _ => Task.CompletedTask }));
        }
        Assert.Single(McpFixtures.Records(_folder), item => item.GetProperty("method").GetString() == "tools/call");
        McpFixtures.AssertExited(_folder);
    }

    [Fact]
    public async Task Cancellation_during_a_call_preserves_cancellation_and_shutdown_kills_an_uncooperative_child()
    {
        var registry = new ToolRegistry();
        await using (var host = new CliMcpHost(registry))
        {
            var definition = McpFixtures.Stdio(_folder, "hang"); definition.ToolTimeoutSeconds = 30;
            await host.ConnectAsync(definition, default);
            var tool = (await registry.GetToolAsync("mcp_fixture_echo"))!;
            using var stop = new CancellationTokenSource();
            var calling = tool.ExecuteAsync("{}", new() { CancellationToken = stop.Token, AskPermissionCallback = _ => Task.CompletedTask });
            using var dispatched = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            while (!McpFixtures.Records(_folder).Any(item => item.GetProperty("method").GetString() == "tools/call"))
                await Task.Delay(10, dispatched.Token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => calling.WaitAsync(TimeSpan.FromSeconds(6)));
        }
        Assert.Single(McpFixtures.Records(_folder), item => item.GetProperty("method").GetString() == "tools/call");
        McpFixtures.AssertExited(_folder);
    }

    [Fact]
    public async Task A_server_ignoring_EOF_is_killed_before_disposal_returns()
    {
        var host = new CliMcpHost(new ToolRegistry()); await host.ConnectAsync(McpFixtures.Stdio(_folder, "ignore-eof"), default);
        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(6)); McpFixtures.AssertExited(_folder);
    }

    [Fact]
    public async Task Existing_tool_ids_cannot_be_replaced_and_explicit_probe_never_touches_live_tools()
    {
        var registry = new ToolRegistry(); var existing = new ExistingTool(); await registry.RegisterAsync(existing);
        await using (var host = new CliMcpHost(registry))
            await Assert.ThrowsAsync<InvalidDataException>(() => host.ConnectAsync(McpFixtures.Stdio(_folder), default));
        Assert.Same(existing, await registry.GetToolAsync(existing.Id)); McpFixtures.AssertExited(_folder);
        await using (var probe = new CliMcpHost(registry, exposeTools: false))
            Assert.Single((await probe.ConnectAsync(McpFixtures.Stdio(_folder), default)).Tools);
        Assert.Same(existing, await registry.GetToolAsync(existing.Id)); McpFixtures.AssertExited(_folder);
    }

    [Fact]
    public async Task Oversized_stdio_frames_fail_and_leave_no_child_or_registered_tools()
    {
        var registry = new ToolRegistry(); await using var host = new CliMcpHost(registry);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ConnectAsync(McpFixtures.Stdio(_folder, "oversize"), default).WaitAsync(TimeSpan.FromSeconds(6)));
        Assert.Empty(await registry.GetToolIdsAsync()); McpFixtures.AssertExited(_folder);
    }

    private sealed class ExistingTool : ITool
    {
        public string Id => "mcp_fixture_echo";
        public string Description => "Existing tool";
        public JsonSchema Parameters => new();
        public Task<ToolResult> ExecuteAsync(string args, ToolContext context) => Task.FromResult(new ToolResult());
    }

    [Fact]
    public async Task Existing_shared_connection_defaults_still_initialize_and_call_without_modern_discovery()
    {
        await using (var connection = new Automaton.Mcp.Integration.McpServerConnection(McpFixtures.Stdio(_folder, "legacy")))
        {
            await connection.ConnectAsync(default);
            Assert.Equal("α😀", (await connection.CallToolAsync("echo", "{\"text\":\"α😀\"}", default)).Text);
        }
        var records = McpFixtures.Records(_folder);
        Assert.Contains(records, record => record.GetProperty("method").GetString() == "initialize");
        Assert.DoesNotContain(records, record => record.GetProperty("method").GetString() == "server/discover");
        Assert.Single(records, record => record.GetProperty("method").GetString() == "tools/call"); McpFixtures.AssertExited(_folder);
    }

    [Fact]
    public async Task A_cleanup_failure_is_reported_after_every_owned_server_has_been_stopped()
    {
        var registry = new FaultRegistry(); var host = new CliMcpHost(registry);
        await host.ConnectAsync(McpFixtures.Stdio(_folder, name: "one"), default);
        await host.ConnectAsync(McpFixtures.Stdio(_folder, name: "two"), default);
        registry.FailNextRemoval = true;
        await Assert.ThrowsAsync<AggregateException>(() => host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(6)));
        McpFixtures.AssertExited(_folder, "one"); McpFixtures.AssertExited(_folder, "two"); Assert.Empty(await registry.GetToolIdsAsync());
    }

    private sealed class FaultRegistry : IToolRegistry
    {
        private readonly ToolRegistry _inner = new();
        internal bool FailNextRemoval;
        public Task RegisterAsync(ITool tool) => _inner.RegisterAsync(tool);
        public Task<bool> UnregisterAsync(string toolId)
        {
            if (FailNextRemoval) { FailNextRemoval = false; throw new IOException("Injected registry cleanup failure"); }
            return _inner.UnregisterAsync(toolId);
        }
        public Task<ITool?> GetToolAsync(string toolId) => _inner.GetToolAsync(toolId);
        public Task<List<string>> GetToolIdsAsync() => _inner.GetToolIdsAsync();
        public Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null) => _inner.GetToolDefinitionsAsync(model, agent);
    }
}
