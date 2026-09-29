using System;
using System.IO;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Xunit;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// The folder roles review: the chat's goal folder, chosen as the goal readout chooses a goal,
/// so a Code Critic reads the goal's repository rather than the chat's home-folder directory.
/// </summary>
public sealed class GoalChatFolderTests : GoalTrackingTestBase
{
    private readonly string _gameRepo = Directory.CreateTempSubdirectory("automaton-goal-folder-").FullName;
    private readonly string _otherRepo = Directory.CreateTempSubdirectory("automaton-goal-folder-").FullName;

    private TrackedGoal GoalIn(string folder, string title) =>
        Service.CreateGoal(Human, new GoalDraft
        {
            Description = title,
            WorkingFolder = folder,
            Tasks = { new GoalTaskDraft { Description = "Do it" } }
        });

    [Fact]
    public void TheBoundGoalsFolder_IsUsed_EvenWhenOtherGoalsAreActive()
    {
        GoalIn(_otherRepo, "Another goal");
        var game = GoalIn(_gameRepo, "The game");
        Service.Bind(Human, "chat-1", game.Id);

        Assert.Equal(_gameRepo, GoalChatFolder.Resolve(Service, ProjectA, "chat-1"));
    }

    [Fact]
    public void AProjectlessChat_FindsItsProject_ThroughTheGoalItIsBoundTo()
    {
        var game = GoalIn(_gameRepo, "The game");
        Service.Bind(Human, "home-chat", game.Id);

        Assert.Equal(_gameRepo, GoalChatFolder.Resolve(Service, null, "home-chat"));
    }

    [Fact]
    public void ABoundChat_UsesItsGoalsProject_NotTheProjectItSitsIn()
    {
        var game = GoalIn(_gameRepo, "The game");
        Service.Bind(Human, "home-chat", game.Id);

        Assert.Equal(_gameRepo, GoalChatFolder.Resolve(Service, "home-folder-project", "home-chat"));
    }

    [Fact]
    public void AnUnboundChat_UsesTheOnlyActiveGoal()
    {
        GoalIn(_gameRepo, "The game");

        Assert.Equal(_gameRepo, GoalChatFolder.Resolve(Service, ProjectA, "chat-9"));
    }

    [Fact]
    public void AnUnboundChat_WithSeveralActiveGoals_GetsNoFolder()
    {
        GoalIn(_gameRepo, "The game");
        GoalIn(_otherRepo, "Another goal");

        Assert.Null(GoalChatFolder.Resolve(Service, ProjectA, "chat-9"));
    }

    [Fact]
    public void AFolderThatIsNotOnThisMachine_IsNotUsed()
    {
        var goal = GoalIn(Path.Combine(_gameRepo, "not-here"), "Elsewhere");
        Service.Bind(Human, "chat-1", goal.Id);

        Assert.Null(GoalChatFolder.Resolve(Service, ProjectA, "chat-1"));
    }

    [Fact]
    public void AChatWithNoProjectAndNoGoal_GetsNoFolder()
    {
        Assert.Null(GoalChatFolder.Resolve(Service, null, "lonely-chat"));
    }
}
