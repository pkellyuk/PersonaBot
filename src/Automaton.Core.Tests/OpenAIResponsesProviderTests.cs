using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Automaton.AI.Interfaces;
using Automaton.AI.Providers;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The <c>openai-responses</c> provider against a fake endpoint that answers in the
/// <c>/responses</c> format. GPT 6.1 Terra on Azure needs it for thinking and tools together
/// (6 Nov 2026); these pin the request it sends and how it reads what comes back.
/// </summary>
public sealed class OpenAIResponsesProviderTests
{
    private static readonly Dictionary<string, JsonSchema> ReadFileTool = new()
    {
        ["read_file"] = new JsonSchema
        {
            Description = "Read a file",
            Type = "object",
            Properties = new Dictionary<string, JsonSchemaProperty>
            {
                ["path"] = new() { Type = "string", Description = "The file" }
            },
            Required = new List<string> { "path" }
        }
    };

    private static readonly Dictionary<string, JsonElement> MediumThinking = new()
    {
        // What a thinking level puts on a provider: the last two are llama-server's alone.
        ["reasoning_effort"] = JsonSerializer.SerializeToElement("medium"),
        ["chat_template_kwargs"] = JsonSerializer.SerializeToElement(new { reasoning_effort = "medium" }),
        ["reasoning_budget_tokens"] = JsonSerializer.SerializeToElement(0)
    };

    [Fact]
    public async Task ATwoStepToolTurn_StreamsThinkingAndTheCall_ThenSendsTheReasoningBackAheadOfIt()
    {
        var asked = 0;
        using var server = new FakeModelEndpoint(_ => ++asked == 1 ? (200, ToolCallStream()) : (200, TextStream("It says hello.")));
        var provider = new OpenAIResponsesProvider(server.BaseUrl, null, MediumThinking);
        var streamed = new StringBuilder();

        var messages = new List<Message>
        {
            new() { Id = "s", Role = "system", Content = "You are Automaton." },
            new() { Id = "u", Role = "user", Content = "What is in a.txt?" }
        };
        var first = await provider.GenerateResponseAsync(messages, ReadFileTool, "gpt-6.1-terra", temperature: 0.2, maxTokens: 4000,
            textDeltaCallback: text => streamed.Append(text));

        Assert.Equal("/v1/responses", server.Paths[0]);
        var call = Assert.Single(first.ToolCalls);
        Assert.Equal("call_1", call.Id);
        Assert.Equal("read_file", call.Tool);
        Assert.Equal("{\"path\":\"a.txt\"}", call.Arguments);
        Assert.Equal("Need to read the file.\n\nThen answer.", first.Reasoning);
        Assert.Equal("tool_calls", first.FinishReason);
        Assert.Equal(100, first.Usage!.InputTokens);
        Assert.Equal(20, first.Usage.OutputTokens);
        var item = Assert.Single(first.ReasoningItems);
        Assert.Equal("rs_1", item.Id);
        Assert.Equal("ENC1", item.EncryptedContent);
        Assert.Contains("Need to read the file.", streamed.ToString());

        var request = JsonNode.Parse(server.Requests[0])!.AsObject();
        Assert.Equal("You are Automaton.", request["instructions"]!.GetValue<string>());
        Assert.Equal("medium", request["reasoning"]!["effort"]!.GetValue<string>());
        Assert.Equal("auto", request["reasoning"]!["summary"]!.GetValue<string>());
        Assert.Equal("reasoning.encrypted_content", request["include"]![0]!.GetValue<string>());
        Assert.False(request["store"]!.GetValue<bool>());
        Assert.Equal(4000, request["max_output_tokens"]!.GetValue<int>());
        Assert.True(request["stream"]!.GetValue<bool>());
        Assert.Null(request["chat_template_kwargs"]);
        Assert.Null(request["reasoning_budget_tokens"]);
        Assert.Null(request["reasoning_effort"]);
        Assert.Null(request["max_tokens"]);
        Assert.Null(request["messages"]);
        var tool = request["tools"]![0]!;
        Assert.Equal("function", tool["type"]!.GetValue<string>());
        Assert.Equal("read_file", tool["name"]!.GetValue<string>());
        Assert.Equal("string", tool["parameters"]!["properties"]!["path"]!["type"]!.GetValue<string>());

        messages.Add(ConversationMessageFactory.CreateAssistantMessage(first));
        messages.Add(ConversationMessageFactory.CreateToolMessage(call, new ToolResult { Output = "hello" }));
        var second = await provider.GenerateResponseAsync(messages, ReadFileTool, "gpt-6.1-terra", textDeltaCallback: _ => { });

        Assert.Equal("It says hello.", second.Text);
        Assert.Equal("stop", second.FinishReason);
        var input = JsonNode.Parse(server.Requests[1])!["input"]!.AsArray();
        Assert.Equal(new[] { "user", "reasoning", "function_call", "function_call_output" }, input.Select(Kind));
        Assert.Equal("ENC1", input[1]!["encrypted_content"]!.GetValue<string>());
        Assert.Equal("rs_1", input[1]!["id"]!.GetValue<string>());
        Assert.Equal("call_1", input[2]!["call_id"]!.GetValue<string>());
        Assert.Equal("{\"path\":\"a.txt\"}", input[2]!["arguments"]!.GetValue<string>());
        Assert.Equal("call_1", input[3]!["call_id"]!.GetValue<string>());
        Assert.Equal("hello", input[3]!["output"]!.GetValue<string>());
    }

    [Fact]
    public async Task EarlierTurnsThinking_AndCallsWithoutTheirOtherHalf_AreLeftOut()
    {
        using var server = new FakeModelEndpoint(_ => (200, TextStream("ok")));
        var provider = new OpenAIResponsesProvider(server.BaseUrl, null);

        var earlier = new Message { Id = "a1", Role = "assistant", Content = "Earlier answer." };
        ProviderReasoningItems.Attach(earlier, new AIResponse { ReasoningItems = { new ProviderReasoningItem { Id = "rs_old", EncryptedContent = "OLD" } } });
        var interrupted = new Message
        {
            Id = "a2",
            Role = "assistant",
            Content = "",
            Parts = { new MessagePart { Type = "tool", Tool = "read_file", CallId = "never_answered", State = new ToolCallState() } }
        };
        var strayResult = new Message
        {
            Id = "t1",
            Role = "tool",
            Content = "result of a call that is not there",
            Parts = { new MessagePart { Type = "tool", Tool = "read_file", CallId = "missing_call" } }
        };

        await provider.GenerateResponseAsync(new List<Message>
        {
            new() { Id = "u1", Role = "user", Content = "First" },
            earlier,
            new() { Id = "u2", Role = "user", Content = "Second" },
            interrupted,
            strayResult
        }, ReadFileTool, "gpt-6.1-terra", textDeltaCallback: _ => { });

        var input = JsonNode.Parse(server.Requests[0])!["input"]!.AsArray();
        Assert.Equal(new[] { "user", "assistant", "user" }, input.Select(Kind));
        Assert.Equal("Earlier answer.", input[1]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnImage_GoesAsAnInputImage()
    {
        using var server = new FakeModelEndpoint(_ => (200, TextStream("A cat.")));
        var provider = new OpenAIResponsesProvider(server.BaseUrl, null);
        var user = new Message
        {
            Id = "u",
            Role = "user",
            Content = "What is this?",
            Attachments = { new ChatAttachment { Kind = ChatAttachmentKind.Image, MediaType = "image/png", Base64Data = "iVBORw0K" } }
        };

        await provider.GenerateResponseAsync(new List<Message> { user }, new(), "gpt-6.1-terra", textDeltaCallback: _ => { });

        var content = JsonNode.Parse(server.Requests[0])!["input"]![0]!["content"]!.AsArray();
        Assert.Equal("input_text", content[0]!["type"]!.GetValue<string>());
        Assert.Equal("input_image", content[1]!["type"]!.GetValue<string>());
        Assert.Equal("data:image/png;base64,iVBORw0K", content[1]!["image_url"]!.GetValue<string>());
    }

    [Fact]
    public async Task AReplyCutOffAtTheOutputLimit_IsTruncated_AndTheHalfWrittenCallIsDropped()
    {
        using var server = new FakeModelEndpoint(_ => (200, Sse(
            new { type = "response.output_item.added", output_index = 0, item = new { type = "function_call", call_id = "call_9", name = "read_file", arguments = "" } },
            new { type = "response.function_call_arguments.delta", output_index = 0, delta = "{\"path\":" },
            new { type = "response.incomplete", response = new { status = "incomplete", incomplete_details = new { reason = "max_output_tokens" }, output = Array.Empty<object>() } })));
        var provider = new OpenAIResponsesProvider(server.BaseUrl, null);

        var reply = await provider.GenerateResponseAsync(Ask("hi"), ReadFileTool, "gpt-6.1-terra", textDeltaCallback: _ => { });

        Assert.True(reply.Truncated);
        Assert.Equal("length", reply.FinishReason);
        Assert.Empty(reply.ToolCalls);
        Assert.Equal(new[] { "read_file" }, reply.TruncatedToolCalls);
    }

    [Fact]
    public async Task AWholeReply_IsRead_ForCallsThatDoNotStream()
    {
        const string whole = """
            {"id":"resp_1","status":"completed","output":[
              {"type":"reasoning","id":"rs_7","encrypted_content":"ENC7","summary":[{"type":"summary_text","text":"Thinking it over."}]},
              {"type":"message","role":"assistant","content":[{"type":"output_text","text":"A short summary."}]}
            ],"usage":{"input_tokens":50,"output_tokens":8,"total_tokens":58}}
            """;
        using var server = new FakeModelEndpoint(_ => (200, whole));
        var provider = new OpenAIResponsesProvider(server.BaseUrl, null);

        var reply = await provider.GenerateResponseAsync(Ask("Summarise"), new(), "gpt-6.1-terra");

        Assert.False(JsonNode.Parse(server.Requests[0])!["stream"]!.GetValue<bool>());
        Assert.Equal("A short summary.", reply.Text);
        Assert.Equal("Thinking it over.", reply.Reasoning);
        Assert.Equal("ENC7", Assert.Single(reply.ReasoningItems).EncryptedContent);
        Assert.Equal("stop", reply.FinishReason);
        Assert.Equal(58, reply.Usage!.TotalTokens);
    }

    [Fact]
    public async Task AnUnverifiedOrganisationsRefusalOfSummaries_DropsTheSummary_AndKeepsTheThinking()
    {
        const string refusal = "{\"error\":{\"message\":\"Your organization must be verified to generate reasoning summaries. Please go to: https://platform.openai.com/settings/organization/general and click on Verify Organization.\",\"type\":\"invalid_request_error\",\"param\":\"reasoning.summary\",\"code\":\"unsupported_value\"}}";
        using var server = new FakeModelEndpoint(body =>
            JsonNode.Parse(body)!["reasoning"]?["summary"] != null ? (400, refusal) : (200, TextStream("fine")));
        Task<AIResponse> Ask() => new OpenAIResponsesProvider(server.BaseUrl, null, MediumThinking)
            .GenerateResponseAsync(OpenAIResponsesProviderTests.Ask("hi"), new(), "gpt-6.1-unverified", textDeltaCallback: _ => { });

        var reply = await Ask();

        Assert.Equal("fine", reply.Text);
        Assert.Equal(2, server.Requests.Count);
        var accepted = JsonNode.Parse(server.Requests[^1])!;
        Assert.Equal("medium", accepted["reasoning"]!["effort"]!.GetValue<string>());
        Assert.Null(accepted["reasoning"]!["summary"]);

        await Ask();
        Assert.Equal(3, server.Requests.Count);
    }

    [Fact]
    public async Task ThinkingOff_SendsEffortNone_WithNoSummaryOrEncryptedReasoning()
    {
        using var server = new FakeModelEndpoint(_ => (200, TextStream("ok")));
        var off = ReasoningEffortSettings.ApplyTo(new ProviderConfig(), ReasoningEffortSettings.None).RequestParameters;
        var provider = new OpenAIResponsesProvider(server.BaseUrl, null, off);

        await provider.GenerateResponseAsync(Ask("hi"), ReadFileTool, "gpt-6.1-terra", textDeltaCallback: _ => { });

        var request = JsonNode.Parse(server.Requests[0])!;
        Assert.Equal("none", request["reasoning"]!["effort"]!.GetValue<string>());
        Assert.Null(request["reasoning"]!["summary"]);
        Assert.Null(request["include"]);
        Assert.Null(request["chat_template_kwargs"]);
    }

    [Fact]
    public async Task NoThinkingLevel_SendsNoReasoning()
    {
        using var server = new FakeModelEndpoint(_ => (200, TextStream("ok")));
        var provider = new OpenAIResponsesProvider(server.BaseUrl, null);

        await provider.GenerateResponseAsync(Ask("hi"), new(), "gpt-4.1", textDeltaCallback: _ => { });

        Assert.Null(JsonNode.Parse(server.Requests[0])!["reasoning"]);
    }

    [Fact]
    public async Task AReplyTheEndpointFailsMidStream_ReachesTheChatWithItsReason()
    {
        using var server = new FakeModelEndpoint(_ => (200, Sse(
            new { type = "response.output_text.delta", output_index = 0, delta = "Partly" },
            new { type = "response.failed", response = new { status = "failed", error = new { code = "server_error", message = "The model crashed" } } })));
        var provider = new OpenAIResponsesProvider(server.BaseUrl, null);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() =>
            provider.GenerateResponseAsync(Ask("hi"), new(), "gpt-6.1-terra", textDeltaCallback: _ => { }));

        Assert.Contains("The model crashed", failure.Message);
    }

    [Fact]
    public void TheFactory_PicksTheFormatByProviderType()
    {
        var factory = new ProviderFactory(NullLoggerFactory.Instance);

        Assert.IsType<OpenAIResponsesProvider>(factory.CreateProvider("terra", new ProviderConfig { Type = "openai-responses", BaseUrl = "http://127.0.0.1:9/v1" }));
        Assert.IsType<LlamaCppHttpProvider>(factory.CreateProvider("qwen", new ProviderConfig { Type = "openai-compatible", BaseUrl = "http://127.0.0.1:9/v1" }));
        Assert.Throws<ArgumentException>(() => factory.CreateProvider("terra", new ProviderConfig { Type = "openai-responses" }));
        Assert.True(RemoteAttachmentPolicy.Capabilities("openai-responses").Images);
    }

    [Fact]
    public void TheSharedDecoder_ReadsBothFormats_SoARemoteReplayOfEitherWorks()
    {
        var responses = OpenAIStreamDecoder.DecodeLine("data: {\"type\":\"response.output_text.delta\",\"output_index\":0,\"delta\":\"Hi\"}");
        Assert.Equal("Hi", Assert.IsType<ContentDeltaEvent>(Assert.Single(responses)).Text);

        // A chat chunk carries "type" only inside its tool calls, and stays a chat chunk.
        var chat = OpenAIStreamDecoder.DecodeLine("data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c\",\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"arguments\":\"{}\"}}]}}]}");
        Assert.Equal("read_file", Assert.IsType<ToolCallDeltaEvent>(Assert.Single(chat)).Name);
    }

    private static List<Message> Ask(string text) => new() { new Message { Id = "u", Role = "user", Content = text } };

    private static string Kind(JsonNode? item) =>
        item!["type"]?.GetValue<string>() is { } type && type != "message" ? type : item["role"]!.GetValue<string>();

    private static string ToolCallStream() => Sse(
        new { type = "response.created", response = new { status = "in_progress" } },
        new { type = "response.output_item.added", output_index = 0, item = new { type = "reasoning", id = "rs_1" } },
        new { type = "response.reasoning_summary_part.added", output_index = 0, summary_index = 0 },
        new { type = "response.reasoning_summary_text.delta", output_index = 0, summary_index = 0, delta = "Need to " },
        new { type = "response.reasoning_summary_text.delta", output_index = 0, summary_index = 0, delta = "read the file." },
        new { type = "response.reasoning_summary_part.added", output_index = 0, summary_index = 1 },
        new { type = "response.reasoning_summary_text.delta", output_index = 0, summary_index = 1, delta = "Then answer." },
        new { type = "response.output_item.done", output_index = 0, item = new { type = "reasoning", id = "rs_1", encrypted_content = "ENC1" } },
        new { type = "response.output_item.added", output_index = 1, item = new { type = "function_call", id = "fc_1", call_id = "call_1", name = "read_file", arguments = "" } },
        new { type = "response.function_call_arguments.delta", output_index = 1, delta = "{\"path\":" },
        new { type = "response.function_call_arguments.delta", output_index = 1, delta = "\"a.txt\"}" },
        new { type = "response.function_call_arguments.done", output_index = 1, arguments = "{\"path\":\"a.txt\"}" },
        new { type = "response.output_item.done", output_index = 1, item = new { type = "function_call", id = "fc_1", call_id = "call_1", name = "read_file", arguments = "{\"path\":\"a.txt\"}" } },
        new
        {
            type = "response.completed",
            response = new
            {
                status = "completed",
                output = new object[] { new { type = "reasoning" }, new { type = "function_call" } },
                usage = new { input_tokens = 100, output_tokens = 20, total_tokens = 120 }
            }
        });

    private static string TextStream(string text) => Sse(
        new { type = "response.output_text.delta", output_index = 0, delta = text },
        new { type = "response.completed", response = new { status = "completed", output = new object[] { new { type = "message" } } } });

    private static string Sse(params object[] events) =>
        string.Concat(events.Select(item =>
        {
            var json = JsonSerializer.Serialize(item);
            return $"event: {JsonNode.Parse(json)!["type"]!.GetValue<string>()}\ndata: {json}\n\n";
        }));
}
