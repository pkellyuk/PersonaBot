using System.Linq;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Xunit;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// Goals as memory: which conversations worked on a goal, and what was decided on it.
/// </summary>
public sealed class GoalMemoryTests : GoalTrackingTestBase
{
    [Fact]
    public void ADecision_IsFoundByItsTerms_AheadOfANote_AndSystemRowsAreNeverReturned()
    {
        var goal = CreateGoal();
        Service.AppendJournal(Model, goal.Id, "note", "Looked at how the cascade delete behaves in sqlite.");
        Service.AppendJournal(Model, goal.Id, "decision", "Keep both raw and compressed hits; do not merge them, because a summary is a lossy account.");
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing, note: "compressed hits next");

        var hits = Service.SearchJournal(ProjectA, "why keep compressed hits separate");

        Assert.Equal("Decision", hits[0].Entry.Kind);
        Assert.Contains("lossy account", hits[0].Entry.Content);
        Assert.Equal(goal.Id, hits[0].GoalId);
        Assert.Equal("Ship the transcript store", hits[0].GoalTitle);
        Assert.DoesNotContain(hits, hit => hit.Entry.Kind == GoalJournalKinds.StatusChange);
    }

    [Fact]
    public void TheJournalSearch_StaysInsideItsProject_UnlessAskedForAll_AndCanBeNarrowedToOneGoal()
    {
        var mine = CreateGoal();
        var other = CreateGoal();
        var elsewhere = Service.CreateGoal(GoalCaller.ForHuman(ProjectB), new GoalDraft { Description = "Another project's goal" });
        Service.AppendJournal(Model, mine.Id, "decision", "Use the unicode61 tokenizer without porter stemming.");
        Service.AppendJournal(Model, other.Id, "decision", "The tokenizer change needs a one-off index rebuild.");
        Service.AppendJournal(GoalCaller.ForModel(ProjectB, "chat-b"), elsewhere.Id, "decision", "Their tokenizer is a different matter entirely.");

        Assert.Equal(2, Service.SearchJournal(ProjectA, "tokenizer").Count);
        Assert.Equal(3, Service.SearchJournal(null, "tokenizer").Count);
        Assert.Equal(mine.Id, Service.SearchJournal(ProjectA, "tokenizer", mine.Id).Single().GoalId);
        Assert.Empty(Service.SearchJournal(ProjectA, "penguin beak fracture"));
        Assert.Empty(Service.SearchJournal(ProjectA, "the of and"));
    }

    [Fact]
    public void LinkedSessions_AreTheChatsThatTouchedTheGoal_AndAForeignGoalIsNotFound()
    {
        var goal = CreateGoal();
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);
        Service.LinkConversation(OtherModel, goal.Id);

        var sessions = Service.LinkedSessionIds(Model, goal.Id);

        Assert.Equal(new[] { "chat-1", "chat-2" }, sessions.OrderBy(id => id));
        Assert.Throws<GoalNotFoundException>(() => Service.LinkedSessionIds(GoalCaller.ForModel(ProjectB, "chat-b"), goal.Id));
    }
}
