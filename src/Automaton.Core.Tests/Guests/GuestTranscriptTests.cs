using System;
using System.Collections.Generic;
using System.Linq;
using Automaton.Core.Interfaces;
using Automaton.Core.Services.Guests;
using Xunit;

namespace Automaton.Core.Tests.Guests;

/// <summary>What a guest is shown is a privacy boundary: these pin what gets through it.</summary>
public sealed class GuestTranscriptTests
{
    private static Message M(string id, string role, string content) => new() { Id = id, Role = role, Content = content };

    private static GuestInviteRecord Invite(bool showHistory = false, string? anchor = null, string name = "Alice") => new(
        "inv-1", "state-1", "Chat", name, "hash", "session", showHistory, anchor,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(7), DateTimeOffset.UtcNow, null, null, null);

    private static List<Message> Chat() =>
    [
        M("s", "system", "You are helpful. Summary of earlier: the owner's tax return."),
        M("1", "user", "Owner's private question"),
        M("2", "assistant", "Owner's private answer"),
        M("3", "user", "[Guest Alice] Hi, I'm Alice"),
        M("4", "assistant", "<think>who is this</think>Hello Alice!"),
        M("5", "user", "Owner says hi too"),
        M("6", "user", "[Guest Bob] And I'm Bob"),
        M("7", "assistant", ""),
        M("8", "tool", "{\"secret\": true}"),
        M("9", "user", "[SYSTEM] Your previous message stopped because it hit the output token limit"),
        M("10", "user", "[tool output] The image attached came from a tool"),
        M("11", "assistant", "Final reply"),
    ];

    [Fact]
    public void Nothing_from_before_the_invite_is_shown_by_default()
    {
        var entries = GuestTranscript.Build(Chat(), Invite(anchor: "2"));

        Assert.DoesNotContain(entries, e => e.Text.Contains("private", StringComparison.Ordinal));
        Assert.Equal("3", entries.First().Id);
    }

    [Fact]
    public void Showing_history_shows_people_and_replies_but_never_system_or_tools()
    {
        var entries = GuestTranscript.Build(Chat(), Invite(showHistory: true));

        Assert.Equal(new[] { "1", "2", "3", "4", "5", "6", "11" }, entries.Select(e => e.Id));
        Assert.DoesNotContain(entries, e => e.Text.Contains("tax return", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.Text.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public void Speakers_are_told_apart_and_tags_and_thinking_removed()
    {
        var entries = GuestTranscript.Build(Chat(), Invite(anchor: "2")).ToDictionary(e => e.Id);

        Assert.Equal(("you", "Alice", "Hi, I'm Alice"), (entries["3"].Who, entries["3"].Name, entries["3"].Text));
        Assert.Equal(("assistant", "Hello Alice!"), (entries["4"].Who, entries["4"].Text));
        Assert.Equal("host", entries["5"].Who);
        Assert.Equal(("guest", "Bob", "And I'm Bob"), (entries["6"].Who, entries["6"].Name, entries["6"].Text));
    }

    [Fact]
    public void When_compaction_removed_the_anchor_what_is_left_is_all_after_it()
    {
        // The anchor "2" and everything before it was compacted into the system message.
        var compacted = Chat().Where(m => m.Id is not ("1" or "2")).ToList();

        var entries = GuestTranscript.Build(compacted, Invite(anchor: "2"));

        Assert.Equal("3", entries.First().Id);
        Assert.DoesNotContain(entries, e => e.Text.Contains("tax return", StringComparison.Ordinal));
    }

    [Fact]
    public void A_user_message_straight_after_a_tool_result_is_the_system_not_a_person()
    {
        var messages = new List<Message>
        {
            M("1", "assistant", ""),
            M("2", "tool", "result"),
            M("3", "user", "You have now made the same tool call 3 times in a row"),
            M("4", "assistant", "Sorry"),
        };

        var entries = GuestTranscript.Build(messages, Invite(showHistory: true));

        Assert.Equal(new[] { "4" }, entries.Select(e => e.Id));
    }

    [Fact]
    public void A_role_continuation_is_hidden()
    {
        var messages = new List<Message> { M("1", "user", GuestTranscript.RoleContinuationOpening + " and continue the task.") };

        Assert.Empty(GuestTranscript.Build(messages, Invite(showHistory: true)));
    }

    [Fact]
    public void Attachments_written_into_an_owner_message_are_cut_off()
    {
        var messages = new List<Message>
        {
            M("1", "user", "Look at this\n\n<attachment name=\"plan.txt\" type=\"text/plain\" path=\"C:\\Users\\alex\\plan.txt\">\nsecret\n</attachment>"),
            M("2", "user", "<attachment name=\"only.txt\" type=\"text/plain\">\nsecret\n</attachment>"),
        };

        var entries = GuestTranscript.Build(messages, Invite(showHistory: true));

        var entry = Assert.Single(entries);
        Assert.Equal("Look at this", entry.Text);
    }

    [Fact]
    public void An_empty_chat_gives_an_empty_transcript()
    {
        Assert.Empty(GuestTranscript.Build(new List<Message>(), Invite()));
        Assert.Empty(GuestTranscript.Build(null, Invite()));
    }
}
