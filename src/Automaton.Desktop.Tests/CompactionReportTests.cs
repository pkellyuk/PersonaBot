using Automaton.Core.Models;
using Automaton.UI.ViewModels;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// What a chat is told when its compaction ends. The failure a person most needs to hear
/// about is the one that used to look like success: the context shrank, and what replaced
/// the older messages was a stub rather than a summary.
/// </summary>
public class CompactionReportTests
{
    private static RemoteConversationStreamEvent Completed(string? outcome, string? error = null) => new()
    {
        Kind = "compaction_completed",
        EstimatedTokens = 905072,
        FinalTokens = 17713,
        CompactionOutcome = outcome,
        ErrorMessage = error
    };

    [Fact]
    public void ARealSummary_IsReportedAsSuccess_WithTheSizes()
    {
        var (text, isFailure) = MainWindowViewModel.DescribeCompaction(Completed(CompactionOutcomes.Summarised));

        Assert.False(isFailure);
        Assert.Contains("905,072 -> 17,713 tokens", text);
        Assert.Contains("Summaries", text);
    }

    [Fact]
    public void AStubInPlaceOfASummary_IsAFailure_AndSaysWhy()
    {
        var (text, isFailure) = MainWindowViewModel.DescribeCompaction(
            Completed(CompactionOutcomes.Stub, "The operation was canceled."));

        Assert.True(isFailure);
        Assert.Contains("THE SUMMARY FAILED", text);
        Assert.Contains("The operation was canceled.", text);
        Assert.Contains("full transcript", text);
    }

    [Fact]
    public void ACompactionThatThrew_IsAFailure()
    {
        var (text, isFailure) = MainWindowViewModel.DescribeCompaction(Completed(CompactionOutcomes.Failed, "boom"));

        Assert.True(isFailure);
        Assert.Contains("boom", text);
        Assert.Contains("not reduced", text);
    }

    [Fact]
    public void NothingToCompact_AndAnOlderSenderWithNoOutcome_AreNotFailures()
    {
        Assert.False(MainWindowViewModel.DescribeCompaction(Completed(CompactionOutcomes.NotApplied)).IsFailure);

        var (text, isFailure) = MainWindowViewModel.DescribeCompaction(Completed(null));
        Assert.False(isFailure);
        Assert.Contains("905,072 -> 17,713 tokens", text);
    }
}
