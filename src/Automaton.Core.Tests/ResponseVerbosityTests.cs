using System;
using System.Collections.Generic;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services.RequestContext;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The per-chat reply length: normal is stored as nothing and sends nothing, so a chat that
/// never touched the dropdown is unchanged; terse and verbose each add one instruction to the
/// request and leave the conversation itself alone.
/// </summary>
public sealed class ResponseVerbosityTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("normal", null)]
    [InlineData("Normal", null)]
    [InlineData("chatty", null)]
    [InlineData("terse", "terse")]
    [InlineData(" TERSE ", "terse")]
    [InlineData("Verbose", "verbose")]
    public void Normalize_KeepsOnlyTheTwoLevelsThatChangeAnything(string? value, string? expected)
    {
        Assert.Equal(expected, ResponseVerbosity.Normalize(value));
    }

    [Fact]
    public void Normal_SendsNoInstruction()
    {
        Assert.Null(ResponseVerbosity.InstructionFor(null));
        Assert.Null(ResponseVerbosity.InstructionFor("normal"));
        Assert.Equal("normal", ResponseVerbosity.Display(null));
    }

    [Fact]
    public void TerseAndVerbose_SendDifferentInstructions()
    {
        var terse = ResponseVerbosity.InstructionFor("terse");
        var verbose = ResponseVerbosity.InstructionFor("verbose");

        Assert.Contains("terse", terse);
        Assert.Contains("do not do less work", terse);
        Assert.Contains("verbose", verbose);
        Assert.NotEqual(terse, verbose);
    }

    [Fact]
    public void TheInstruction_RidesOnTheLastUserMessage_AndTheConversationIsUntouched()
    {
        var chat = new ToolContext
        {
            SessionId = "chat",
            ResponseVerbosity = "terse",
            Messages = new List<Message>
            {
                new() { Id = "s", Role = "system", Content = "You are Automaton." },
                new() { Id = "u", Role = "user", Content = "What changed?" }
            }
        };

        var text = new VerbosityContextProvider().BuildTransientContext(chat, Array.Empty<string>());
        var sent = RequestContextProviders.Attach(chat.Messages, text!);

        Assert.StartsWith("What changed?", sent[1].Content);
        Assert.Contains("[Reply length: terse]", sent[1].Content);
        Assert.Equal("What changed?", chat.Messages[1].Content);
    }

    [Fact]
    public void ANormalChat_GetsNothingFromTheProvider()
    {
        var chat = new ToolContext { SessionId = "chat", Messages = new List<Message>() };

        Assert.Null(new VerbosityContextProvider().BuildTransientContext(chat, Array.Empty<string>()));
    }
}
