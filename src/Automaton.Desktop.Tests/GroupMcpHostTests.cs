using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.GroupChat;
using Automaton.Desktop.Services.GroupChat;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// The group chat MCP endpoint over real HTTP on 127.0.0.1 (MULTICHAT.md §6): what an MCP client
/// such as Claude Code sends, and what it gets back.
/// </summary>
public sealed class GroupMcpHostTests : IAsyncDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "automaton-group-mcp-host-tests", Guid.NewGuid().ToString("N"));
    private readonly ConfigDatabase _database;
    private readonly GroupChatService _service;
    private readonly GroupMcpHost _host;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly int _port = FreePort();

    public GroupMcpHostTests()
    {
        _database = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        _service = new GroupChatService(new ConfigDatabaseGroupChatStore(_database), () => null, seedWorkChat: _ => Task.CompletedTask);
        _host = new GroupMcpHost(_service, new FixedConfig(new AppConfig { GroupChat = new GroupChatConfig { McpEnabled = true, McpPort = _port } }));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _service.Dispose();
        _http.Dispose();
        _database.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task An_agent_joins_over_http_and_takes_its_turn()
    {
        await _host.RestartAsync();
        Assert.True(_host.IsRunning, _host.Error);
        Assert.Equal($"http://127.0.0.1:{_port}/mcp", _host.Url);

        var group = _service.CreateGroup("pricing", _directory);
        var token = _service.AddAgentMember(group.Id, "Claude").Token;

        // No token, a browser page's origin, and a GET are all turned away.
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(null, Rpc(1, "tools/list"))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(token, Rpc(1, "tools/list"), origin: "https://evil.example")).Status);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _http.GetAsync(_host.Url)).StatusCode);

        var init = await PostAsync(token, Rpc(1, "initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" }), origin: $"http://localhost:{_port}");
        Assert.Equal(HttpStatusCode.OK, init.Status);
        Assert.Equal("application/json", init.ContentType);
        Assert.Equal("2025-06-18", init.Json!["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(token, "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}")).Status);

        // Operator speaks; the agent waits, is given the turn, and replies.
        var since = 0L;
        _service.PostFromOperator(group.Id, "Claude, what do you think?");
        JsonNode result;
        do
        {
            result = (await PostAsync(token, Rpc(2, "tools/call", new JsonObject { ["name"] = "group_wait", ["arguments"] = new JsonObject { ["since"] = since, ["timeout_s"] = 10 } }))).Json!["result"]!["structuredContent"]!;
            since = result["latest_seq"]!.GetValue<long>();
        }
        while (result["your_turn"]!.GetValue<string>() == "none");

        Assert.Equal("reply", result["your_turn"]!.GetValue<string>());
        var posted = await PostAsync(token, Rpc(3, "tools/call", new JsonObject { ["name"] = "group_post", ["arguments"] = new JsonObject { ["text"] = "Fine by me." } }));
        Assert.False(posted.Json!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains(_service.LatestMessages(group.Id, 10), message => message.Text == "Fine by me.");

        // Turned off in Settings: it stops listening.
        _service.StopDiscussion(group.Id);
        await _host.DisposeAsync();
        Assert.False(_host.IsRunning);
    }

    private async Task<(HttpStatusCode Status, string? ContentType, JsonNode? Json)> PostAsync(string? token, string body, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _host.Url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (token != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (origin != null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text));
    }

    private static string Rpc(int id, string method, JsonObject? parameters = null) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() }.ToJsonString();

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class FixedConfig : IConfigService
    {
        private readonly AppConfig _config;

        public FixedConfig(AppConfig config)
        {
            _config = config;
        }

        public AppConfig LoadConfig(string? directory = null) => _config;

        public AppConfig LoadOrCreateConfig(string? directory = null) => _config;

        public void SaveConfig(AppConfig config, string? directory = null)
        {
        }

        public string GetConfigPath() => string.Empty;

        public string GetCachedConfigPath() => string.Empty;
    }
}
