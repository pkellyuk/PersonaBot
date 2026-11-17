using System.Numerics;
using PersonaBot;
using PersonaBot.Mascot;
using Xunit;

/// <summary>
/// The bot on screen acts out its AI's work off the desktop: which tools are which kind of work, and a bot at work
/// moves through random moves with tags over its head, never freezing on one, and settles when the work stops.
/// </summary>
public sealed class BotWorkTests
{
    [Theory]
    [InlineData("write", MascotActor.Work.Code)]
    [InlineData("bash", MascotActor.Work.Run)]
    [InlineData("read", MascotActor.Work.Read)]
    [InlineData("cu_screenshot", MascotActor.Work.Read)]
    [InlineData("cu_find_text", MascotActor.Work.Read)]
    [InlineData("task_list", MascotActor.Work.Plan)]
    [InlineData("question", MascotActor.Work.Think)]
    public void EachToolIsAKindOfWork(string tool, MascotActor.Work work) => Assert.Equal(work, PersonaBotView.WorkFor(tool));

    [Theory]
    [InlineData("cu_click")]
    [InlineData("cu_type")]
    [InlineData("guide_point")]
    public void TheDesktopsMouseAndKeyboardAreActedOutByFollowingThePointer(string tool) => Assert.Null(PersonaBotView.WorkFor(tool));

    [Fact]
    public void ABotAtWorkMovesThroughRandomMovesWithTagsAndSettlesAfter()
    {
        var actor = new MascotActor("coder", new MascotModel(MascotOutfit.Coder), new Vector2(600, 400)) { Goal = new Vector2(600, 400) };
        var tags = new HashSet<string>();
        var poses = new HashSet<string>();
        // A minute of writing code, told every frame as the companion does (moves and tags are random: a minute makes
        // a run without a single tag vanishingly unlikely).
        for (var frame = 0; frame < 60 * 60; frame++)
        {
            actor.AtWork(MascotActor.Work.Code);
            actor.Update(1 / 60f);
            if (actor.Tag != null) tags.Add(actor.Tag);
            poses.Add($"{actor.Model.ArmRight.Orientation?.ToString() ?? "rest"}|{actor.Model.ArmLeft.Orientation?.ToString() ?? "rest"}");
            Assert.True(float.IsFinite(actor.Position.X) && float.IsFinite(actor.Position.Y));
        }
        Assert.NotEmpty(tags);
        Assert.All(tags, tag => Assert.Contains(tag, new[] { "</>", "{ }", "( );", "=>", "#!" }));
        // Its arm went through many positions: it didn't freeze on one move.
        Assert.True(poses.Count > 20, $"only {poses.Count} arm positions");
        // Told nothing for a while: it stops acting it out and its tag goes.
        for (var frame = 0; frame < 60 * 3; frame++) actor.Update(1 / 60f);
        Assert.Null(actor.Tag);
    }
}
