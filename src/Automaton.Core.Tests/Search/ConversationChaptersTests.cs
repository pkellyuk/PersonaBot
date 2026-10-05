using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests.Search;

/// <summary>
/// A compaction used to replace the previous summary outright, so a conversation compacted
/// twice remembered its latest stretch and nothing before it. These pin the replacement: each
/// summary is a chapter that is kept, the context carries a contents page of the earlier ones,
/// and the page never leaks into what is stored as a chapter.
/// </summary>
public sealed class ConversationChaptersTests : IDisposable
{
    private const string SummaryHeader = "[Compressed conversation summary]";
    private const string Prompt = "You are Automaton.";

    private readonly string _directory;
    private readonly ConfigDatabase _source;

    public ConversationChaptersTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "automaton-chapters-tests", Guid.NewGuid().ToString("N"));
        _source = new ConfigDatabase(Path.Combine(_directory, "config.db"));
    }

    public void Dispose()
    {
        _source.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static ConversationCompressionSettings Settings => new()
    {
        ContextLimitTokens = 100_000,
        RecentMessagesToKeep = 2,
        SummaryMaxCharacters = 6000
    };

    /// <summary>A model small enough that the transcript budget is its 24,000-character floor.</summary>
    private static ConversationCompressionSettings SmallBudget => new()
    {
        ContextLimitTokens = 8_000,
        RecentMessagesToKeep = 2,
        SummaryMaxCharacters = 6000
    };

    private static Message Say(string role, string text) => new() { Id = Guid.NewGuid().ToString(), Role = role, Content = text };

    /// <summary>A context with a system prompt and one exchange about <paramref name="topic"/>, plus a tail to keep.</summary>
    private static ToolContext ContextAbout(string topic) => new()
    {
        Messages =
        [
            Say("system", Prompt),
            Say("user", $"Let us sort out {topic}."),
            Say("assistant", $"Done: {topic} is sorted."),
            Say("user", "Good. Next thing."),
            Say("assistant", "Ready.")
        ]
    };

    private static void Continue(ToolContext context, string topic)
    {
        context.Messages.Add(Say("user", $"Now look at {topic}."));
        context.Messages.Add(Say("assistant", $"Looked at {topic}; it was fine."));
        context.Messages.Add(Say("user", "Carry on."));
        context.Messages.Add(Say("assistant", "Carrying on."));
    }

    private static bool Compact(ToolContext context) =>
        ConversationContextCompressor.ForceCompact(context, Settings, out _, out _);

    // ── The contents page ──────────────────────────────────────────────────

    [Fact]
    public void TheFirstCompaction_HasNoContentsPage_BecauseNothingCameBeforeIt()
    {
        var context = ContextAbout("the parcel for order 88213");

        Assert.True(Compact(context));

        var system = context.Messages[0].Content;
        Assert.Contains(SummaryHeader, system);
        Assert.Contains("88213", system);
        Assert.DoesNotContain(ConversationChapters.IndexHeader, system);
    }

    [Fact]
    public void ASecondCompaction_KeepsAPointerToTheFirstSummary_InsteadOfDroppingIt()
    {
        var context = ContextAbout("the parcel for order 88213");
        Compact(context);
        Continue(context, "the invoice for the Lisbon office");

        Assert.True(Compact(context));

        var system = context.Messages[0].Content;
        var index = ConversationChapters.ParseIndex(system).ToList();

        // The new summary is about the invoice; the parcel is no longer in it. Before the
        // contents page, that was the last the model ever knew of the parcel.
        Assert.Contains("Lisbon", ConversationChapters.StripIndex(CompressionSupport.ExtractSummary(system)!));
        var entry = Assert.Single(index);
        Assert.Equal(1, entry.Number);
        Assert.Contains("88213", entry.Title);
        Assert.Contains("chapter 2", system);
        Assert.Contains(ConversationChapters.ToolId, system);
    }

    [Fact]
    public void EveryLaterCompaction_AddsOneLine_AndKeepsTheNumbersItAlreadyGave()
    {
        var context = ContextAbout("the parcel for order 88213");
        Compact(context);
        Continue(context, "the invoice for the Lisbon office");
        Compact(context);
        var second = CompressionSupport.ExtractSummary(context.Messages[0].Content);
        Continue(context, "the broken turnstile at gate four");

        Assert.True(Compact(context));

        var index = ConversationChapters.ParseIndex(context.Messages[0].Content).ToList();
        Assert.Equal([1, 2], index.Select(entry => entry.Number));
        Assert.Contains("88213", index[0].Title);
        Assert.Contains("Lisbon", second);
        Assert.Equal(ConversationChapters.TitleOf(second), index[1].Title);
        Assert.Contains("chapter 3", context.Messages[0].Content);

        // One contents page, not one per compaction stacked up.
        Assert.Equal(1, context.Messages[0].Content.Split(ConversationChapters.IndexHeader).Length - 1);
    }

    [Fact]
    public void TheContentsPage_IsNotPartOfTheChapter_ThatGetsStoredAndSearched()
    {
        var context = ContextAbout("the parcel for order 88213");
        Compact(context);
        Continue(context, "the invoice for the Lisbon office");
        Compact(context);

        var system = context.Messages[0].Content;
        var chapter = CompressionSupport.ExtractSummary(system);

        Assert.NotNull(chapter);
        Assert.StartsWith(SummaryHeader, chapter);
        Assert.DoesNotContain(ConversationChapters.IndexHeader, chapter);
        Assert.DoesNotContain("88213", chapter);
        Assert.Equal(Prompt, CompressionSupport.StripSummary(system));
    }

    [Fact]
    public void WithoutTheTool_ThePageSendsTheModelToThePerson_NotToAToolItWasNeverGiven()
    {
        var page = ConversationChapters.WithIndex(SummaryHeader + "\n- newest", [(1, "the parcel")], toolOffered: false);

        Assert.DoesNotContain(ConversationChapters.ToolId, page);
        Assert.Contains("Summaries", page);
        Assert.Contains("1. the parcel", page);
    }

    [Fact]
    public void ALongStory_ListsItsLatestChapters_AndSaysTheToolHasTheRest()
    {
        var earlier = Enumerable.Range(1, 55).Select(number => (number, $"stretch {number}")).ToList();

        var page = ConversationChapters.WithIndex(SummaryHeader + "\n- newest", earlier);
        var listed = ConversationChapters.ParseIndex(page).ToList();

        Assert.Equal(40, listed.Count);
        Assert.Equal(16, listed[0].Number);
        Assert.Equal(55, listed[^1].Number);
        Assert.Contains("chapters 1-15 are not listed here", page);
        Assert.Contains("chapter 56", page);
    }

    [Theory]
    [InlineData("[Compressed conversation summary]\nEstimated tokens at compaction: 9. Safe threshold: 4.\n- user: fix the turnstile", "user: fix the turnstile")]
    [InlineData("[Compressed conversation summary]\nTOK 9>4; older ctx compacted.\n\nRecent messages:\n- assistant: gate four reopened", "assistant: gate four reopened")]
    [InlineData("[Compressed conversation summary]\n", "(no text)")]
    public void AChaptersTitle_IsItsFirstLineThatSaysSomething(string summary, string expected)
    {
        Assert.Equal(expected, ConversationChapters.TitleOf(summary));
    }

    // ── The summary survives the system message being rewritten ────────────

    [Fact]
    public void AFreshPrompt_TakesTheSummary_OfTheSystemMessageItReplaces()
    {
        // What happened on 4 Oct 2026: a chat compacted, and the next thing to rewrite its
        // system message - a settings update, the desktop laying its own copy over the saved
        // one - put a bare prompt in its place. The summary was gone before it was ever stored.
        var context = ContextAbout("the parcel for order 88213");
        Compact(context);
        Continue(context, "the invoice for the Lisbon office");
        Compact(context);
        var compacted = context.Messages[0].Content;

        var rewritten = CompressionSupport.AdoptSummary("You are Automaton, with a new prompt.", [compacted]);

        Assert.StartsWith("You are Automaton, with a new prompt.", rewritten);
        Assert.Equal(CompressionSupport.ExtractSummary(compacted), CompressionSupport.ExtractSummary(rewritten));
        Assert.Equal(CompressionSupport.ExtractSummaryBlock(compacted), CompressionSupport.ExtractSummaryBlock(rewritten));
        Assert.Contains(ConversationChapters.IndexHeader, rewritten);
        Assert.Equal("You are Automaton, with a new prompt.", CompressionSupport.StripSummary(rewritten));
    }

    [Fact]
    public void TheNewerSummary_Wins_OverOneACopyWasStillHolding()
    {
        var stale = CompressionSupport.MergeSummary(Prompt, SummaryHeader + "\n- chapter one, long superseded");
        var current = CompressionSupport.MergeSummary(Prompt, SummaryHeader + "\n- chapter two, what the turn left");

        var adopted = CompressionSupport.AdoptSummary(stale, [current]);

        Assert.Contains("chapter two", adopted);
        Assert.DoesNotContain("chapter one", adopted);
        Assert.Equal(1, adopted.Split(SummaryHeader).Length - 1);
    }

    [Fact]
    public void WithNothingToAdopt_ThePromptIsLeftAsItIs()
    {
        var withOwn = CompressionSupport.MergeSummary(Prompt, SummaryHeader + "\n- its own summary");

        Assert.Equal(Prompt, CompressionSupport.AdoptSummary(Prompt, [Prompt, null, string.Empty]));
        Assert.Equal(withOwn, CompressionSupport.AdoptSummary(withOwn, [Prompt]));
        Assert.Null(CompressionSupport.ExtractSummaryBlock(Prompt));
    }

    // ── The store is the authority on numbering ────────────────────────────

    [Fact]
    public void StoredChapters_NumberAConversation_CompactedBeforeThePageExisted()
    {
        // Three compactions happened under the old code: three rows stored, and a system
        // message holding only the latest summary with no contents page to count.
        SaveStateRow("state-1", "session-1");
        _source.RecordConversationSummary("state-1", SummaryHeader + "\n- the parcel for order 88213");
        _source.RecordConversationSummary("state-1", SummaryHeader + "\n- the invoice for Lisbon");
        _source.RecordConversationSummary("state-1", SummaryHeader + "\n- the turnstile at gate four");
        var host = CompressionSupport.MergeSummary(Prompt, SummaryHeader + "\n- the turnstile at gate four");

        var stored = ConversationChapters.LoadForSession("session-1", _source);
        var earlier = ConversationChapters.EarlierTitles(host, stored);

        Assert.Equal([1, 2, 3], earlier.Select(entry => entry.Number));
        Assert.Contains("88213", earlier[0].Title);
        Assert.Contains("gate four", earlier[2].Title);
    }

    [Fact]
    public void ASummaryNotYetSaved_StillGetsItsPlace_AfterTheStoredOnes()
    {
        SaveStateRow("state-1", "session-1");
        _source.RecordConversationSummary("state-1", SummaryHeader + "\n- the parcel for order 88213");
        var host = CompressionSupport.MergeSummary(Prompt, SummaryHeader + "\n- the invoice for Lisbon");

        var earlier = ConversationChapters.EarlierTitles(host, ConversationChapters.LoadForSession("session-1", _source));

        Assert.Equal([1, 2], earlier.Select(entry => entry.Number));
        Assert.Contains("Lisbon", earlier[1].Title);
    }

    [Fact]
    public void Chapters_AreFoundFromTheSession_AndCountedPerConversation()
    {
        SaveStateRow("state-1", "session-1");
        SaveStateRow("director/main", "session-director");
        _source.RecordConversationSummary("state-1", SummaryHeader + "\n- one");
        _source.RecordConversationSummary("state-1", SummaryHeader + "\n- two");
        _source.RecordConversationSummary("director/main", SummaryHeader + "\n- the director's first stretch");

        Assert.Equal("state-1", _source.FindStateIdBySession("session-1"));
        Assert.Null(_source.FindStateIdBySession("nobody"));
        Assert.Null(ConversationChapters.LoadForSession("nobody", _source));

        var counts = _source.LoadConversationSummaryCounts();
        Assert.Equal(2, counts["state-1"]);
        Assert.Equal(1, counts["director/main"]);

        var director = ConversationChapters.LoadForSession("session-director", _source);
        var chapter = Assert.Single(director!);
        Assert.Equal(1, chapter.Number);
        Assert.Equal("the director's first stretch", chapter.Title);
    }

    [Fact]
    public void AChapter_IsStoredWhenItIsWritten_AndTheLaterSaveDoesNotStoreItAgain()
    {
        // A turn that compacts in its first minutes and runs for an hour: the chapter must be
        // in the store, and so in the tree, long before the turn's own save.
        SaveStateRow("state-1", "session-1");
        var summary = SummaryHeader + "\nTOK 9>4; older ctx compacted.\n- the parcel for order 88213\n";

        Assert.True(ConversationChapters.TryStore("session-1", summary, _source));

        var chapter = Assert.Single(ConversationChapters.LoadForSession("session-1", _source)!);
        Assert.Contains("88213", chapter.Title);

        // What the save path later reads back out of the compacted system message.
        var merged = CompressionSupport.MergeSummary(Prompt, ConversationChapters.WithIndex(summary, []));
        Assert.False(_source.RecordConversationSummary("state-1", CompressionSupport.ExtractSummary(merged)!));
        Assert.Single(_source.LoadConversationSummaries("state-1"));
    }

    [Fact]
    public void StoringAChapter_ForASessionNobodyHasSaved_DoesNothing()
    {
        Assert.False(ConversationChapters.TryStore("never-saved", SummaryHeader + "\n- something", _source));
        Assert.False(ConversationChapters.TryStore(null, SummaryHeader + "\n- something", _source));
        Assert.False(ConversationChapters.TryStore("session-1", "  ", _source));
    }

    // ── What the summariser is shown ───────────────────────────────────────

    [Fact]
    public void AStretchThatFits_IsShownWhole()
    {
        var messages = new List<Message> { Say("user", "first"), Say("assistant", "second") };

        var transcript = CompressionSupport.BuildCompressionTranscript(messages, Settings);

        Assert.Contains("first", transcript);
        Assert.Contains("second", transcript);
        Assert.DoesNotContain("not shown", transcript);
    }

    [Fact]
    public void AStretchTooLongToShow_KeepsItsEnd_NotOnlyItsBeginning()
    {
        // 60 messages of about 1,000 characters against a 24,000-character budget. The old
        // transcript stopped after the first 24: the summary described how the stretch began
        // and nothing of where it had got to.
        var messages = Enumerable.Range(1, 60)
            .Select(number => Say(number % 2 == 1 ? "user" : "assistant", $"message-{number:000} " + new string('x', 980)))
            .ToList();

        var transcript = CompressionSupport.BuildCompressionTranscript(messages, SmallBudget);

        Assert.Contains("message-001", transcript);
        Assert.Contains("message-060", transcript);
        Assert.Contains("message-050", transcript);
        Assert.DoesNotContain("message-030", transcript);
        Assert.Contains("from the middle of this stretch are not shown", transcript);
        Assert.True(transcript.Length <= 24_000 + 200, $"transcript was {transcript.Length} characters");

        // More of the room goes to the end than to the beginning.
        var shown = Enumerable.Range(1, 60).Where(number => transcript.Contains($"message-{number:000}")).ToList();
        Assert.True(shown.Count(number => number > 30) > shown.Count(number => number <= 30));
    }

    [Fact]
    public void OneEnormousMessage_DoesNotEmptyTheTranscript()
    {
        var messages = new List<Message> { Say("user", "opening"), Say("tool", new string('y', 90_000) + " the-very-end") };

        var transcript = CompressionSupport.BuildCompressionTranscript(messages, SmallBudget);

        Assert.Contains("opening", transcript);
        Assert.Contains("the-very-end", transcript);
        Assert.True(transcript.Length <= 24_000 + 200, $"transcript was {transcript.Length} characters");
    }

    private void SaveStateRow(string stateId, string sessionId)
    {
        var state = new ConversationState { SessionId = sessionId };
        var now = DateTime.UtcNow.ToString("O");
        _source.Execute(@"
            INSERT INTO ConversationState (Id, State, SessionId, Revision, CreatedAt, UpdatedAt)
            VALUES (@Id, @State, @Session, 1, @Now, @Now)",
            new SqliteParameter("@Id", stateId),
            new SqliteParameter("@State", JsonSerializer.Serialize(state)),
            new SqliteParameter("@Session", sessionId),
            new SqliteParameter("@Now", now));
    }

    [Theory]
    [InlineData(0, 24000)]          // context size unknown: the old fixed figure
    [InlineData(8000, 24000)]       // a small model: never below it
    [InlineData(105000, 210000)]    // a local 105k model: 52,500 tokens' worth
    [InlineData(1000000, 2000000)]  // a million-token model: half a million tokens' worth
    public void TheSummariserIsShownHalfTheModelsContext(int contextLimitTokens, int expectedCharacters)
    {
        var settings = new ConversationCompressionSettings { ContextLimitTokens = contextLimitTokens, SummaryMaxCharacters = 6000 };

        Assert.Equal(expectedCharacters, settings.GetSummaryTranscriptCharacterBudget());
    }
}
