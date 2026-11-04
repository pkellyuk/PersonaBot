using System.Text;
using Automaton.AI.Interfaces;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Core.Tests;

public sealed class StreamUsageTests
{
    [Theory]
    [InlineData("\"choices\":[],")]
    [InlineData("\"choices\":null,")]
    [InlineData("")]
    public void Usage_only_chunks_reach_the_response_without_text_or_tools(string choices)
    {
        var events = OpenAIStreamDecoder.DecodeLine("data: {" + choices + "\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":23,\"total_tokens\":123}}");
        Assert.Equal(new UsageEvent(100, 23, 123), Assert.Single(events));
        var response = new AIResponse(); var content = new StringBuilder(); var reasoning = new StringBuilder();
        var tools = new Dictionary<int, StreamingToolCallBuilder>(); var emitted = new List<string>();
        LlmStreamApplier.Apply(events[0], content, reasoning, tools, response, emitted.Add, new LiveThinkBlockState());
        Assert.Equal(123, response.Usage!.TotalTokens); Assert.Empty(content.ToString()); Assert.Empty(reasoning.ToString()); Assert.Empty(tools); Assert.Empty(emitted);
    }

    [Theory]
    [InlineData("data: {\"choices\":[]}")]
    [InlineData("data: {\"choices\":null,\"usage\":null}")]
    [InlineData("data: {}")]
    public void Chunks_without_usage_or_choices_do_not_fabricate_accounting(string line)
        => Assert.Empty(OpenAIStreamDecoder.DecodeLine(line));

    [Fact]
    public void Chunks_with_a_choice_keep_the_existing_event_order()
    {
        var events = OpenAIStreamDecoder.DecodeLine("""
            data: {"choices":[{"finish_reason":"stop","delta":{"reasoning_content":"reason","content":"answer","tool_calls":[{"index":0,"id":"call","type":"function","function":{"name":"read","arguments":"{}"}}]}}],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12}}
            """);
        Assert.Collection(events,
            item => Assert.IsType<FinishEvent>(item), item => Assert.IsType<ReasoningDeltaEvent>(item),
            item => Assert.IsType<ContentDeltaEvent>(item), item => Assert.IsType<ToolCallDeltaEvent>(item),
            item => Assert.Equal(new UsageEvent(10, 2, 12), item));
    }
}
