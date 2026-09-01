using Automaton.Cli.Services;
using Automaton.Core.Models;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class RemoteConversationRequestFactoryTests
{
    [Fact]
    public void CreateStreamingSend_builds_existing_remote_protocol_payload()
    {
        var body = RemoteConversationRequestFactory.CreateStreamingSend(
            "state-1",
            "Remote chat",
            "C:/peer-fallback",
            "hello peer",
            "system prompt");

        Assert.Equal(SessionInputBody.KindConversationSendStreaming, body.Kind);
        Assert.Equal("state-1", body.StateId);
        Assert.Equal("Remote chat", body.DisplayName);
        Assert.Equal("C:/peer-fallback", body.FallbackWorkingDirectory);
        Assert.Equal("hello peer", body.UserMessage);
        Assert.Equal("system prompt", body.SystemPrompt);
        Assert.Null(body.SelectedProviderKey);
        Assert.Null(body.SelectedModelId);
        Assert.Null(body.ReasoningEffort);
    }

    [Fact]
    public void CreateStreamingSend_rejects_missing_state_or_message()
    {
        Assert.Throws<ArgumentException>(() =>
            RemoteConversationRequestFactory.CreateStreamingSend("", "chat", ".", "hello"));
        Assert.Throws<ArgumentException>(() =>
            RemoteConversationRequestFactory.CreateStreamingSend("state-1", "chat", ".", ""));
    }
}
