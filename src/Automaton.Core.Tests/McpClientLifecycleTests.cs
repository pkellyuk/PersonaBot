using System.Text.Json.Nodes;
using Automaton.Mcp.Client;
using Automaton.Mcp.Transport;
using Xunit;

namespace Automaton.Core.Tests;

public sealed class McpClientLifecycleTests
{
    [Fact]
    public async Task Existing_clients_keep_the_initialize_contract_and_version()
    {
        var wire = new Wire(); await using var client = new McpClient(wire, "legacy");
        await client.InitializeAsync(default);
        Assert.Equal(new[] { "initialize", "notifications/initialized" }, wire.Messages.Select(item => item["method"]!.GetValue<string>()));
        Assert.Equal("2025-06-18", wire.Messages[0]["params"]!["protocolVersion"]!.GetValue<string>());
        Assert.Null(wire.Messages[0]["params"]!["_meta"]);
    }

    [Fact]
    public async Task Modern_discovery_supplies_request_metadata_and_does_not_initialize_a_session()
    {
        var wire = new Wire(); await using var client = new McpClient(wire, "modern", new());
        await client.InitializeAsync(default); await client.ListToolsAsync(default);
        var result = await client.CallToolAsync("echo", "{\"text\":\"α😀\"}", TimeSpan.FromSeconds(1), default);
        Assert.Equal("α😀", result.Text); Assert.Equal("2026-07-28", client.NegotiatedProtocolVersion);
        Assert.Equal(new[] { "server/discover", "tools/list", "tools/call" }, wire.Messages.Select(item => item["method"]!.GetValue<string>()));
        Assert.All(wire.Messages, request =>
        {
            Assert.Equal("2026-07-28", request["params"]!["_meta"]!["io.modelcontextprotocol/protocolVersion"]!.GetValue<string>());
            Assert.IsType<JsonObject>(request["params"]!["_meta"]!["io.modelcontextprotocol/clientCapabilities"]);
        });
    }

    [Theory]
    [InlineData(-32601)]
    [InlineData(-32602)]
    [InlineData(-32000)]
    public async Task Ordinary_pre_initialize_errors_fall_back_without_executing_a_tool(int code)
    {
        var wire = new Wire { DiscoverError = code }; await using var client = new McpClient(wire, "legacy", new());
        await client.InitializeAsync(default);
        Assert.Equal(new[] { "server/discover", "initialize", "notifications/initialized" }, wire.Messages.Select(item => item["method"]!.GetValue<string>()));
        Assert.Equal("2025-11-25", wire.Messages[1]["params"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal("2025-06-18", client.NegotiatedProtocolVersion);
    }

    [Theory]
    [InlineData(-32020)]
    [InlineData(-32021)]
    [InlineData(-32022)]
    public async Task Recognized_modern_errors_never_downgrade_or_run_a_tool(int code)
    {
        var wire = new Wire { DiscoverError = code }; await using var client = new McpClient(wire, "modern", new());
        await Assert.ThrowsAsync<NotSupportedException>(() => client.InitializeAsync(default)); Assert.Single(wire.Messages);
    }

    [Theory]
    [InlineData("input_required")]
    [InlineData("future_result")]
    public async Task Unsupported_result_types_are_explicit_instead_of_empty_success(string resultType)
    {
        var wire = new Wire(); await using var client = new McpClient(wire, "modern", new()); await client.InitializeAsync(default);
        wire.ResultType = resultType;
        await Assert.ThrowsAsync<NotSupportedException>(() => client.CallToolAsync("echo", "{}", TimeSpan.FromSeconds(1), default));
        Assert.Equal(1, wire.Messages.Count(item => item["method"]!.GetValue<string>() == "tools/call"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_and_response_wait_share_one_deadline_and_external_cancellation_is_preserved(bool hangDuringSend)
    {
        var wire = new Wire(); await using var client = new McpClient(wire, "modern", new()); await client.InitializeAsync(default);
        wire.IgnoreCalls = true; wire.HangDuringSend = hangDuringSend;
        await Assert.ThrowsAsync<TimeoutException>(() => client.CallToolAsync("echo", "{}", TimeSpan.FromMilliseconds(30), default).WaitAsync(TimeSpan.FromSeconds(2)));
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CallToolAsync("echo", "{}", TimeSpan.FromSeconds(5), stop.Token).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, wire.Messages.Count(item => item["method"]!.GetValue<string>() == "tools/call"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Listing_limits_and_repeated_cursors_are_not_silent_truncation(bool repeated)
    {
        var wire = new Wire { RepeatCursor = repeated, TwoTools = !repeated }; await using var client = new McpClient(wire, "modern", new() { MaximumTools = 1, MaximumListPages = 3 });
        await client.InitializeAsync(default);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ListToolsAsync(default));
        Assert.True(wire.Messages.Count <= 3);
    }

    [Fact]
    public async Task Unadvertised_server_requests_fail_explicitly_without_detached_replies_or_client_execution()
    {
        var wire = new Wire(); await using var client = new McpClient(wire, "modern", new()); await client.InitializeAsync(default);
        wire.RequestClientCapability = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CallToolAsync("echo", "{}", TimeSpan.FromSeconds(1), default));
        Assert.Equal(2, wire.Messages.Count); Assert.DoesNotContain(wire.Messages, item => item["error"] != null);
    }

    [Fact]
    public async Task Array_arguments_are_rejected_before_sending_a_tool_call()
    {
        var wire = new Wire(); await using var client = new McpClient(wire, "modern", new()); await client.InitializeAsync(default);
        await Assert.ThrowsAsync<ArgumentException>(() => client.CallToolAsync("echo", "[]", TimeSpan.FromSeconds(1), default));
        Assert.Single(wire.Messages);
    }

    private sealed class Wire : IMcpTransport
    {
        internal readonly List<JsonObject> Messages = [];
        internal int? DiscoverError;
        internal bool IgnoreCalls, HangDuringSend, RepeatCursor, TwoTools;
        internal bool RequestClientCapability;
        internal string ResultType = "complete";
        public event Action<JsonObject>? MessageReceived;
        public event Action<string>? Closed;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
        {
            Messages.Add((JsonObject)message.DeepClone());
            var method = message["method"]!.GetValue<string>(); var id = message["id"];
            if (id == null) return;
            if (method == "tools/call" && RequestClientCapability)
            { MessageReceived?.Invoke(new() { ["jsonrpc"] = "2.0", ["id"] = "unsolicited", ["method"] = "sampling/createMessage", ["params"] = new JsonObject() }); return; }
            if (method == "tools/call" && IgnoreCalls) { if (HangDuringSend) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); return; }
            if (method == "server/discover" && DiscoverError is int code)
            { MessageReceived?.Invoke(new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = "unsupported" } }); return; }
            JsonObject result = method switch
            {
                "server/discover" => new() { ["resultType"] = "complete", ["supportedVersions"] = new JsonArray("2026-07-28"), ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() } },
                "initialize" => new() { ["protocolVersion"] = "2025-06-18", ["serverInfo"] = new JsonObject { ["name"] = "Fixture", ["version"] = "1" } },
                "tools/list" => new() { ["tools"] = TwoTools ? new JsonArray(Tool("echo"), Tool("other")) : RepeatCursor ? new JsonArray() : new JsonArray(Tool("echo")), ["nextCursor"] = RepeatCursor ? "same" : null },
                _ => new() { ["resultType"] = ResultType, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message["params"]?["arguments"]?["text"]?.GetValue<string>() ?? "OK" }) }
            };
            MessageReceived?.Invoke(new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result });
        }
        private static JsonObject Tool(string name) => new() { ["name"] = name, ["inputSchema"] = new JsonObject { ["type"] = "object" } };
        public ValueTask DisposeAsync() { Closed?.Invoke("disposed"); return ValueTask.CompletedTask; }
    }
}
