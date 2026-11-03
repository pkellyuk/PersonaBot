using Avalonia.Headless;
using Automaton.Core.Models;
using Automaton.UI.Models;
using Automaton.UI.ViewModels;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// The 11:51 reset of 29 Oct 2026: a long remote chat opened as a 100-entry slice, and each idle
/// refresh fetched a bigger slice. Bubble numbers were estimated from the slice size, so the same
/// bubble was #281 in one and #191 in the next, the merge rejected every match on the number,
/// and the view was rebuilt three times in ten seconds.
/// </summary>
[Collection(AvaloniaHeadlessCollection.Name)]
public sealed class PagedTranscriptMergeTests
{
    private static ChatSessionState NewSession() => new()
    {
        Key = "remote:device:thread",
        WorkingDirectory = string.Empty,
        PersistencePath = string.Empty,
        Messages = [],
        Context = null!,
        PersistenceService = null!
    };

    private static List<ChatMessage> Turns(int first, int count)
    {
        var messages = new List<ChatMessage>();
        for (var turn = first; turn < first + count; turn++)
        {
            messages.Add(ChatMessage.UserMessage($"question {turn}"));
            messages.Add(ChatMessage.AssistantMessage($"answer {turn}"));
        }

        return messages;
    }

    [Fact]
    public Task SameBubblesNumberedFromDifferentSliceSizesStillMerge() => Run(() =>
    {
        var session = NewSession();
        var shown = Turns(first: 20, count: 5);
        MainWindowViewModel.NumberVisibleMessages(shown, startIndex: 281);
        session.Messages.ReplaceAll(shown);

        // A bigger slice of the same conversation: five older turns, then the same five.
        var incoming = Turns(first: 15, count: 10);
        MainWindowViewModel.NumberVisibleMessages(incoming, startIndex: 181);

        Assert.True(MainWindowViewModel.TryApplyRemoteMessagesWithoutReset(session, incoming));
        Assert.Same(shown[0], session.Messages.First(m => m.Content == "question 20"));
        Assert.Equal(20, session.Messages.Count);
    });

    [Fact]
    public Task ExactNumbersThatDisagreeStillVetoAMatch() => Run(() =>
    {
        var session = NewSession();
        var shown = Turns(first: 1, count: 2);
        MainWindowViewModel.NumberVisibleMessages(shown, startIndex: 1);
        session.Messages.ReplaceAll(shown);

        // Whole conversations both, so the numbers are exact - and here they disagree.
        var incoming = Turns(first: 0, count: 1).Concat(Turns(first: 1, count: 2)).ToList();
        MainWindowViewModel.NumberVisibleMessages(incoming, startIndex: 1);
        incoming.RemoveAt(0);
        incoming.RemoveAt(0);

        Assert.False(MainWindowViewModel.TryApplyRemoteMessagesWithoutReset(session, incoming));
    });

    [Fact]
    public Task DifferentContentWithApproximateNumbersStillFails() => Run(() =>
    {
        var session = NewSession();
        var shown = Turns(first: 20, count: 2);
        MainWindowViewModel.NumberVisibleMessages(shown, startIndex: 281);
        session.Messages.ReplaceAll(shown);

        var incoming = new List<ChatMessage>
        {
            ChatMessage.UserMessage("something else"),
            ChatMessage.AssistantMessage("entirely")
        };
        MainWindowViewModel.NumberVisibleMessages(incoming, startIndex: 181);

        Assert.False(MainWindowViewModel.TryApplyRemoteMessagesWithoutReset(session, incoming));
    });

    [Fact]
    public void PagedSliceStartsAtItsFirstUserMessage()
    {
        var slice = new List<RemoteConversationTranscriptMessage>
        {
            new() { Role = "tool", Content = "result of a call made above the cut" },
            new() { Role = "assistant", Content = "the end of an older answer" },
            new() { Role = "user", Content = "next question" },
            new() { Role = "assistant", Content = "answer" }
        };

        Assert.Equal(2, MainWindowViewModel.FindFirstUserTranscriptMessage(slice));
    }

    [Fact]
    public void SliceWithNoUserMessageIsLeftWhole()
    {
        var slice = new List<RemoteConversationTranscriptMessage>
        {
            new() { Role = "assistant", Content = "one long turn" },
            new() { Role = "tool", Content = "result" }
        };

        Assert.Equal(-1, MainWindowViewModel.FindFirstUserTranscriptMessage(slice));
    }

    private static async Task Run(Action test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(NativeChatTestApp));
        await session.Dispatch(test, CancellationToken.None);
    }
}
