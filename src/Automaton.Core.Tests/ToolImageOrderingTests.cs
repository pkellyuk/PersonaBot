using System.Collections.Generic;
using System.Linq;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// An assistant message's tool calls must be answered by consecutive tool messages. Two
/// screenshots in one message used to put the first image between the two results, and
/// DeepSeek refused every request of that chat with "insufficient tool messages following
/// tool_calls message" (24 Sep 2026).
/// </summary>
public sealed class ToolImageOrderingTests
{
    private static Message Assistant(params string[] callIds) => new()
    {
        Id = "a",
        Role = "assistant",
        Parts = callIds.Select(id => new MessagePart { Type = "tool", Tool = "cu_screenshot", CallId = id }).ToList()
    };

    private static Message Result(string callId) => new()
    {
        Id = "r-" + callId,
        Role = "tool",
        Content = "screenshot taken",
        Parts = { new MessagePart { Type = "tool", Tool = "cu_screenshot", CallId = callId } }
    };

    private static Message Image(string callId) => new()
    {
        Id = "i-" + callId,
        Role = "user",
        Content = "[image from cu_screenshot]",
        Parts = { new MessagePart { Type = ToolImageMessages.PartType, Tool = "cu_screenshot", CallId = callId } }
    };

    private static Message User(string text) => new() { Id = "u", Role = "user", Content = text };

    private static string Shape(IEnumerable<Message> messages) => string.Join(" ", messages.Select(message => message.Id));

    [Fact]
    public void TwoScreenshotsInOneMessageKeepTheirResultsTogether()
    {
        var messages = new List<Message> { User("look"), Assistant("c1", "c2"), Result("c1"), Image("c1"), Result("c2"), Image("c2") };

        var moved = ToolImageMessages.KeepToolResultsTogether(messages);

        Assert.Equal(1, moved);
        Assert.Equal("u a r-c1 r-c2 i-c1 i-c2", Shape(messages));
    }

    [Fact]
    public void OneCallPerMessageIsAlreadyInOrder()
    {
        var messages = new List<Message> { User("look"), Assistant("c1"), Result("c1"), Image("c1"), Assistant("c2"), Result("c2"), Image("c2") };
        var before = Shape(messages);

        Assert.Equal(0, ToolImageMessages.KeepToolResultsTogether(messages));
        Assert.Equal(before, Shape(messages));
    }

    [Fact]
    public void ARealUserMessageIsNeverMoved()
    {
        var messages = new List<Message> { Assistant("c1", "c2"), Result("c1"), User("stop"), Result("c2") };
        var before = Shape(messages);

        Assert.Equal(0, ToolImageMessages.KeepToolResultsTogether(messages));
        Assert.Equal(before, Shape(messages));
    }

    [Fact]
    public void ThreeCallsWithImagesInBetweenAreAllRepaired()
    {
        var messages = new List<Message> { Assistant("c1", "c2", "c3"), Result("c1"), Image("c1"), Result("c2"), Image("c2"), Result("c3"), Image("c3"), User("next") };

        Assert.Equal(2, ToolImageMessages.KeepToolResultsTogether(messages));
        Assert.Equal("a r-c1 r-c2 r-c3 i-c1 i-c2 i-c3 u", Shape(messages));
    }

    [Fact]
    public void NothingToDoForShortOrNullLists()
    {
        Assert.Equal(0, ToolImageMessages.KeepToolResultsTogether(null));
        Assert.Equal(0, ToolImageMessages.KeepToolResultsTogether(new List<Message> { Assistant("c1"), Result("c1") }));
    }
}
