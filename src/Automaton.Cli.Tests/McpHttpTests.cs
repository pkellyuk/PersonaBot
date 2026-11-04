using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Cli.Services;
using Automaton.Core.Services;
using Automaton.Mcp.Client;
using Automaton.Mcp.Transport;
using Xunit;

namespace Automaton.Cli.Tests;

[Collection("SearchHistoryUi")]
public sealed class McpHttpTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Modern_HTTP_metadata_and_parameter_headers_match_and_a_final_SSE_reply_closes_the_stream(bool legacy)
    {
        var unicode = " α+😀\n ";
        await using var server = new McpHttpFixture(request =>
        {
            if (request.Method == "DELETE") return new(202, "");
            var method = request.Body!["method"]!.GetValue<string>();
            if (legacy && method == "server/discover") return new(400, "legacy handshake required");
            if (method == "notifications/initialized") return new(202, "");
            JsonObject result = method switch
            {
                "server/discover" => new() { ["resultType"] = "complete", ["supportedVersions"] = new JsonArray("2026-07-28"), ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() } },
                "initialize" => new() { ["protocolVersion"] = "2025-11-25", ["serverInfo"] = new JsonObject { ["name"] = "Legacy fixture" } },
                "tools/list" => new() { ["tools"] = new JsonArray(new JsonObject { ["name"] = "echo", ["inputSchema"] = JsonNode.Parse("""{"type":"object","properties":{"text":{"type":"string","x-mcp-header":"Text"}}}""") }) },
                _ => new() { ["resultType"] = "complete", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "HTTP result" }) }
            };
            return McpHttpFixture.Result(request, result, sse: method == "tools/call", keepOpen: method == "tools/call", session: legacy && method == "initialize" ? "fixture-session" : null);
        });
        var registry = new ToolRegistry();
        await using (var host = new CliMcpHost(registry))
        {
            await host.ConnectAsync(new() { Name = "http", Transport = "http", Url = server.Url, ToolTimeoutSeconds = 2 }, default);
            var tool = (await registry.GetToolAsync("mcp_http_echo"))!;
            Assert.Equal("HTTP result", (await tool.ExecuteAsync(JsonSerializer.Serialize(new { text = unicode }), new() { AskPermissionCallback = _ => Task.CompletedTask })).Output);
            await server.StreamClosed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        var call = Assert.Single(server.Requests, request => request.Body?["method"]?.GetValue<string>() == "tools/call");
        Assert.Equal(legacy ? "2025-11-25" : "2026-07-28", call.Headers["MCP-Protocol-Version"]);
        if (legacy) { Assert.Equal("fixture-session", call.Headers["Mcp-Session-Id"]); Assert.Single(server.Requests, request => request.Method == "DELETE"); }
        else
        {
            Assert.Equal("tools/call", call.Headers["Mcp-Method"]); Assert.Equal("echo", call.Headers["Mcp-Name"]);
            Assert.Equal("=?base64?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(unicode)) + "?=", call.Headers["Mcp-Param-Text"]);
            Assert.Equal("2026-07-28", call.Body!["params"]!["_meta"]!["io.modelcontextprotocol/protocolVersion"]!.GetValue<string>());
            Assert.DoesNotContain(server.Requests, request => request.Method == "DELETE");
        }
        Assert.Empty(await registry.GetToolIdsAsync());
    }

    [Fact]
    public async Task Authentication_errors_do_not_trigger_legacy_fallback_or_expose_credentials()
    {
        await using var server = new McpHttpFixture(_ => new(401, "Bearer secret-value"));
        await using var host = new CliMcpHost(new ToolRegistry());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.ConnectAsync(new() { Name = "http", Transport = "http", Url = server.Url, Headers = new() { ["Authorization"] = "Bearer secret-value" } }, default));
        Assert.Contains("401", error.Message); Assert.DoesNotContain("secret-value", error.Message); Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Bounded_HTTP_bodies_fail_before_JSON_parsing_and_never_fall_back()
    {
        await using var server = new McpHttpFixture(_ => new(200, new string('x', 2048)));
        await using var client = new McpClient(new HttpTransport(server.Url, new Dictionary<string, string>(), "http", 1024), "http", new());
        await Assert.ThrowsAsync<IOException>(() => client.InitializeAsync(default)); Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData("{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\",\"x-mcp-header\":\"X\"}}}")]
    [InlineData("{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"string\",\"x-mcp-header\":\"Bad Header\"}}}")]
    [InlineData("{\"allOf\":[{\"type\":\"string\",\"x-mcp-header\":\"X\"}]}")]
    [InlineData("{\"properties\":{\"x\":{\"type\":\"string\",\"x-mcp-header\":\"X\"},\"y\":{\"type\":\"string\",\"x-mcp-header\":\"x\"}}}")]
    public async Task Invalid_parameter_header_schemas_are_excluded(string schema)
    {
        await using var transport = new HttpTransport("http://127.0.0.1:1/mcp", new Dictionary<string, string>(), "http", 1024);
        Assert.Empty(transport.SetToolSchemas([new() { Name = "bad", InputSchema = JsonSerializer.Deserialize<JsonElement>(schema) }]));
    }
}
