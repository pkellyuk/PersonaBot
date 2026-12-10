using System;
using System.Net.Http;
using Automaton.AI.Services;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// A provider refusing a request that does not fit its context must be recognised whichever
/// server says it, because recognising it is what turns a failed send into compact-and-resend.
/// </summary>
public sealed class ContextOverflowParsingTests
{
    [Fact]
    public void Strata_IsRecognised_WithItsCounts()
    {
        var error = new HttpRequestException(
            "HTTP BadRequest from https://relay.example.net/v1/chat/completions: {\"error\": {\"type\": \"invalid_request_error\", " +
            "\"message\": \"prompt (121087 tokens) + max tokens (10000) exceeds the context (131072); requests are never truncated\"}}");

        Assert.True(ConversationTurnProcessor.TryParseContextOverflow(error, out var promptTokens, out var contextSize));
        Assert.Equal(121087, promptTokens);
        Assert.Equal(131072, contextSize);
    }

    [Fact]
    public void LlamaCpp_IsStillRecognised_WithItsCounts()
    {
        var error = new InvalidOperationException("send failed", new HttpRequestException(
            "{\"error\":{\"code\":400,\"message\":\"request (129195 tokens) exceeds the available context size (128000 tokens), try increasing it\"," +
            "\"type\":\"exceed_context_size_error\",\"n_prompt_tokens\":129195,\"n_ctx\":128000}}"));

        Assert.True(ConversationTurnProcessor.TryParseContextOverflow(error, out var promptTokens, out var contextSize));
        Assert.Equal(129195, promptTokens);
        Assert.Equal(128000, contextSize);
    }

    [Fact]
    public void AnOrdinaryBadRequest_IsNotAnOverflow()
    {
        var error = new HttpRequestException("HTTP BadRequest: {\"error\": {\"type\": \"invalid_request_error\", \"message\": \"unknown model\"}}");

        Assert.False(ConversationTurnProcessor.TryParseContextOverflow(error, out _, out _));
    }
}
