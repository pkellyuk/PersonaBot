using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.Core.Services.GroupChat;
using Automaton.Mcp.Server;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests.GroupChat;

/// <summary>The group chat MCP server, driven with the JSON-RPC an MCP client sends.</summary>
public sealed class GroupMcpServerTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "automaton-group-mcp-tests", Guid.NewGuid().ToString("N"));
    private readonly ConfigDatabase _database;
    private readonly GroupChatService _service;
    private readonly GroupMcpServer _server;
    private readonly GroupChatInfo _group;
    private readonly string _token;

    public GroupMcpServerTests()
    {
        _database = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        _service = new GroupChatService(new ConfigDatabaseGroupChatStore(_database), () => null, seedWorkChat: _ => Task.CompletedTask);
        _server = new GroupMcpServer(_service);
        _group = _service.CreateGroup("pricing", _directory);
        _token = _service.AddAgentMember(_group.Id, "Claude").Token;
    }

    public void Dispose()
    {
        _service.Dispose();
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
    public async Task A_request_without_the_agents_token_is_refused()
    {
        var reply = await _server.HandleAsync("Bearer agt_nope", Rpc(1, "tools/list"), CancellationToken.None);

        Assert.Equal(401, reply.Status);
        Assert.Equal(401, (await _server.HandleAsync(null, Rpc(1, "tools/list"), CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Initialize_echoes_a_supported_version_and_lists_the_tools()
    {
        var init = await Call(Rpc(1, "initialize", new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject() }));
        Assert.Equal("2025-06-18", init["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Contains("group_wait", init["result"]!["instructions"]!.GetValue<string>());

        var notification = await _server.HandleAsync("Bearer " + _token, "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", CancellationToken.None);
        Assert.Equal(202, notification.Status);
        Assert.Null(notification.Body);

        var list = await Call(Rpc(2, "tools/list"));
        var names = list["result"]!["tools"]!.AsArray().Select(tool => tool!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(new[] { "group_info", "group_read", "group_wait", "group_post", "group_pass", "group_work", "group_done", "group_set_mode" }, names);
        Assert.DoesNotContain(names, name => name.Contains("assign"));
    }

    [Fact]
    public async Task An_agent_waits_for_its_turn_and_posts_through_tools()
    {
        var info = await Tool("group_info");
        Assert.Equal("Claude", info["you"]!["name"]!.GetValue<string>());
        var since = info["latest_seq"]!.GetValue<long>();

        var refused = await Call(Rpc(3, "tools/call", new JsonObject { ["name"] = "group_post", ["arguments"] = new JsonObject { ["text"] = "hi" } }));
        Assert.True(refused["result"]!["isError"]!.GetValue<bool>());

        _service.PostFromOperator(_group.Id, "@Claude what do you think? no, just talk", assignLeadingMentions: false);
        JsonObject waited;
        do
        {
            waited = await Tool("group_wait", new JsonObject { ["since"] = since, ["timeout_s"] = 5 });
            since = waited["latest_seq"]!.GetValue<long>();
        }
        while (waited["your_turn"]!.GetValue<string>() == "none");

        Assert.Equal("reply", waited["your_turn"]!.GetValue<string>());
        Assert.False(waited["may_pass"]!.GetValue<bool>());
        var pass = await Call(Rpc(4, "tools/call", new JsonObject { ["name"] = "group_pass", ["arguments"] = new JsonObject() }));
        Assert.True(pass["result"]!["isError"]!.GetValue<bool>());

        var posted = await Tool("group_post", new JsonObject { ["text"] = "Looks sound to me." });
        Assert.True(posted["ok"]!.GetValue<bool>());

        var read = await Tool("group_read", new JsonObject { ["since"] = 0 });
        var last = read["messages"]!.AsArray().Last()!;
        Assert.Equal("you", last["from"]!.GetValue<string>());
        Assert.Equal("Looks sound to me.", last["text"]!.GetValue<string>());
    }

    private async Task<JsonObject> Tool(string name, JsonObject? arguments = null)
    {
        var reply = await Call(Rpc(9, "tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments ?? new JsonObject() }));
        Assert.False(reply["result"]!["isError"]!.GetValue<bool>(), reply.ToJsonString());
        return reply["result"]!["structuredContent"]!.AsObject();
    }

    private async Task<JsonObject> Call(string body)
    {
        var reply = await _server.HandleAsync("Bearer " + _token, body, CancellationToken.None);
        Assert.Equal(200, reply.Status);
        return JsonNode.Parse(reply.Body!)!.AsObject();
    }

    private static string Rpc(int id, string method, JsonObject? parameters = null) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() }.ToJsonString();
}
