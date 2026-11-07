using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.GroupChat;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Automaton.Core.Tests.GroupChat;

/// <summary>
/// A member's chat turn through the real runner and turn processor, against a local endpoint:
/// only the read-only allowlist is offered, anything else is refused unrun, and pass ends it.
/// </summary>
public sealed class GroupTurnRunnerTests
{
    [Fact]
    public async Task Only_allowlisted_tools_are_offered_others_are_refused_and_pass_ends_the_turn()
    {
        var answers = new Queue<string>(new[]
        {
            ToolCalls(("c1", "shell", "{\"command\":\"del /q *\"}"), ("c2", "read", "{\"file_path\":\"a.txt\"}")),
            ToolCalls(("c3", GroupChatToolPolicy.PassToolId, "{}"))
        });
        using var server = new FakeModelEndpoint(_ => (200, answers.Dequeue()));
        var (runner, read, shell) = await BuildAsync(server.BaseUrl);

        var result = await runner.RunGroupTurnAsync(Request(mayPass: true));

        Assert.True(result.Passed);
        Assert.Equal(1, read.Calls);
        Assert.Equal(0, shell.Calls);
        Assert.Equal(2, server.Requests.Count);

        var offered = ToolNames(server.Requests[0]);
        Assert.Contains("read", offered);
        Assert.Contains(GroupChatToolPolicy.PassToolId, offered);
        Assert.DoesNotContain("shell", offered);

        // The refusal reached the model as the shell call's result.
        Assert.Contains("group chat is read-only", server.Requests[1]);
    }

    [Fact]
    public async Task A_member_that_must_answer_is_not_offered_pass_and_its_words_are_the_reply()
    {
        using var server = new FakeModelEndpoint(_ => (200, Text("<think>hmm</think>Flash is cheaper by about 3x.")));
        var (runner, _, _) = await BuildAsync(server.BaseUrl);

        var result = await runner.RunGroupTurnAsync(Request(mayPass: false));

        Assert.False(result.Passed);
        Assert.Equal("Flash is cheaper by about 3x.", result.Text);
        Assert.DoesNotContain(GroupChatToolPolicy.PassToolId, ToolNames(server.Requests[0]));
    }

    [Fact]
    public async Task Answering_PASS_in_words_is_a_pass()
    {
        using var server = new FakeModelEndpoint(_ => (200, Text("**PASS**")));
        var (runner, _, _) = await BuildAsync(server.BaseUrl);

        var result = await runner.RunGroupTurnAsync(Request(mayPass: true));

        Assert.True(result.Passed);
    }

    [Fact]
    public async Task A_member_whose_provider_is_gone_is_not_answered_by_another_model()
    {
        using var server = new FakeModelEndpoint(_ => (200, Text("hello")));
        var (runner, _, _) = await BuildAsync(server.BaseUrl);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunGroupTurnAsync(Request(mayPass: true) with { ProviderKey = "missing" }));

        Assert.Contains("not available", error.Message);
        Assert.Empty(server.Requests);
    }

    private static GroupTurnRequest Request(bool mayPass) => new(
        "g1",
        "m1",
        "Qwen",
        "fake",
        "qwen3",
        null,
        Environment.CurrentDirectory,
        new List<Message>
        {
            new() { Id = "s", Role = "system", Content = "You are Qwen." },
            new() { Id = "u", Role = "user", Content = "[Operator] which is cheaper?" }
        },
        new GroupTurn("g1", "Qwen", GroupChatToolPolicy.AllowedFor(mayPass), mayPass));

    private static async Task<(RemoteConversationService Runner, CountingTool Read, CountingTool Shell)> BuildAsync(string baseUrl)
    {
        var config = new AppConfig
        {
            DefaultProvider = "fake",
            Providers = new Dictionary<string, ProviderConfig>
            {
                ["fake"] = new ProviderConfig { Type = "llamacpp", BaseUrl = baseUrl, DefaultModel = "qwen3", MaxContextTokens = 32768 }
            }
        };
        var llm = new LlmConfig { Model = "qwen3", MaxTokens = 1024 };
        var registry = new ToolRegistry();
        var read = new CountingTool("read");
        var shell = new CountingTool("shell");
        await registry.RegisterAsync(read);
        await registry.RegisterAsync(shell);
        var processor = new ConversationTurnProcessor(new NoProvider(), registry, llm, config);
        var runner = new RemoteConversationService(
            processor,
            new ConversationCompressionSettings { ContextLimitTokens = 32768 },
            new ProviderFactory(NullLoggerFactory.Instance),
            config,
            llm);
        return (runner, read, shell);
    }

    private static List<string> ToolNames(string requestBody)
    {
        var root = JsonDocument.Parse(requestBody).RootElement;
        return root.TryGetProperty("tools", out var tools)
            ? tools.EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToList()
            : new List<string>();
    }

    private static string Text(string content) =>
        JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content }, finish_reason = "stop" } } });

    private static string ToolCalls(params (string Id, string Name, string Arguments)[] calls) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        role = "assistant",
                        content = (string?)null,
                        tool_calls = calls.Select(call => new { id = call.Id, type = "function", function = new { name = call.Name, arguments = call.Arguments } }).ToArray()
                    },
                    finish_reason = "tool_calls"
                }
            }
        });

    private sealed class CountingTool : ITool
    {
        public CountingTool(string id)
        {
            Id = id;
        }

        public int Calls { get; private set; }

        public string Id { get; }

        public string Description => $"The {Id} tool.";

        public JsonSchema Parameters { get; } = new() { Type = "object" };

        public Task<ToolResult> ExecuteAsync(string args, ToolContext context)
        {
            Calls++;
            return Task.FromResult(new ToolResult { Title = Id, Output = "contents of a.txt" });
        }
    }

    private sealed class NoProvider : IAIProvider
    {
        public string Id => "none";

        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model, double? temperature = null,
            int? maxTokens = null, System.Threading.CancellationToken cancellationToken = default, Action<string>? textDeltaCallback = null,
            Automaton.Core.Streaming.RawStreamRecorder? rawStreamRecorder = null) =>
            throw new InvalidOperationException("The member's own provider must be used.");
    }
}
