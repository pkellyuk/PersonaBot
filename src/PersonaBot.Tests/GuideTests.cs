using Automaton.Core.Interfaces;
using PersonaBot;
using Xunit;

/// <summary>Guide Me's core: the guide's tools, who has the desktop, the questions, and what a guide chat is offered.</summary>
public sealed class GuideTests
{
    private sealed class QuietShell : IGuestShell
    {
        public Task<string> ExecuteAsync(string script, CancellationToken token = default) => Task.FromResult("ok\nExit code: 0");
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }

    /// <summary>A guide that answers as told, and remembers what it was asked.</summary>
    private sealed class FakeGuide : IGuide
    {
        public GuidePointRequest? Pointed;
        public QuestionRequest? Asked;
        public string? Offered;
        public GuideReply Reply = new(GuideOutcome.Clicked, null, 510, 305);
        public GuideOfferOutcome OfferReply;

        public Task<GuideReply> PointAsync(GuidePointRequest request, CancellationToken token) { Pointed = request; return Task.FromResult(Reply); }
        public Task<QuestionResponse> AskAsync(QuestionRequest request, CancellationToken token) { Asked = request; return Task.FromResult(new QuestionResponse { Answer = "Blue", SelectedOptions = ["Blue"] }); }
        public Task<GuideOfferOutcome> OfferAsync(string step, CancellationToken token) { Offered = step; return Task.FromResult(OfferReply); }
    }

    private static async Task<T> WithTools<T>(Func<GuestTools, Task<T>> test)
    {
        var runtime = new QemuRuntime(Path.GetTempPath());
        await using (runtime)
        {
            using var tools = new GuestTools(new GuestComputer(runtime), new QuietShell());
            return await test(tools);
        }
    }

    [Fact]
    public async Task PointingShowsTheGuideAndReportsTheClick()
    {
        var guide = new FakeGuide();
        var result = await WithTools(tools =>
        {
            tools.Guide = guide;
            return tools.ExecuteAsync(GuidePointTool.ToolId, """{ "at": "500,300", "say": "Click Buy, top right" }""", CancellationToken.None);
        });
        Assert.NotNull(guide.Pointed);
        Assert.Equal(500, guide.Pointed!.X);
        Assert.Equal(300, guide.Pointed.Y);
        Assert.Equal("Click Buy, top right", guide.Pointed.Say);
        Assert.True(guide.Pointed.WaitForClick);
        Assert.Contains("clicked the desktop at 510,305", result.Output);
        Assert.Contains("screenshot", result.Output);
    }

    [Theory]
    [InlineData("""{ "at": "500,300", "say": "Pick a colour", "options": "Blue | Black |  | Blue | A very long option that goes on and on and on well past sixty characters" }""")]
    [InlineData("""{ "at": "500,300", "say": "Pick a colour", "options": ["Blue", "Black", "", "Blue", "A very long option that goes on and on and on well past sixty characters"] }""")]
    public async Task PointingCanOfferClickableReplies(string args)
    {
        var guide = new FakeGuide();
        await WithTools(tools =>
        {
            tools.Guide = guide;
            return tools.ExecuteAsync(GuidePointTool.ToolId, args, CancellationToken.None);
        });
        Assert.Equal(3, guide.Pointed!.Options!.Count);
        Assert.Equal("Blue", guide.Pointed.Options[0]);
        Assert.Equal("Black", guide.Pointed.Options[1]);
        Assert.True(guide.Pointed.Options[2].Length <= 60);
    }

    [Fact]
    public async Task DoItForMeTellsTheBotToDoTheStepAndLeavesControlAlone()
    {
        // The Control switch is the person's: the guide never changes it (the bubble points at it when it's wrong).
        var guide = new FakeGuide { Reply = new GuideReply(GuideOutcome.DoIt) };
        var (output, afterDoIt, afterNext) = await WithTools(async tools =>
        {
            tools.Guide = guide;
            tools.GuideActive = true;
            tools.PersonHasControl = false;
            var result = await tools.ExecuteAsync(GuidePointTool.ToolId, """{ "at": "100,100", "say": "Click Next" }""", CancellationToken.None);
            var now = tools.PersonHasControl;
            guide.Reply = new GuideReply(GuideOutcome.Done);
            await tools.ExecuteAsync(GuidePointTool.ToolId, """{ "at": "100,100", "say": "Now check it" }""", CancellationToken.None);
            return (result.Output, now, tools.PersonHasControl);
        });
        Assert.Contains("Do it for me", output);
        Assert.Contains("never type passwords", output);
        Assert.False(afterDoIt);
        Assert.False(afterNext);
    }

    [Fact]
    public void TheGuideAsksWithClickableChoices()
    {
        var prompt = GuideRules.Prompt.ReplaceLineEndings(" ");
        Assert.Contains("clickable options", prompt);
        Assert.Contains("never ask an open question when you can offer choices", prompt);
        Assert.Contains("Do it for me", prompt);
    }

    [Fact]
    public async Task WithoutAGuideOnScreenPointingSaysSo()
    {
        var result = await WithTools(tools => tools.ExecuteAsync(GuidePointTool.ToolId, """{ "at": "500,300", "say": "Click Buy" }""", CancellationToken.None));
        Assert.Equal("No guide", result.Title);
    }

    [Fact]
    public async Task AnAcceptedOfferLeavesControlAsThePersonSetIt()
    {
        var guide = new FakeGuide { OfferReply = GuideOfferOutcome.DoStep };
        var (afterOffer, afterPoint) = await WithTools(async tools =>
        {
            tools.Guide = guide;
            tools.GuideActive = true;
            tools.PersonHasControl = false;
            var offer = await tools.ExecuteAsync(GuideOfferTool.ToolId, """{ "step": "fill in the address" }""", CancellationToken.None);
            Assert.Equal("Yes: do it", offer.Title);
            var now = tools.PersonHasControl;
            await tools.ExecuteAsync(GuidePointTool.ToolId, """{ "at": "100,100", "say": "Now check it" }""", CancellationToken.None);
            return (now, tools.PersonHasControl);
        });
        Assert.Equal("fill in the address", guide.Offered);
        Assert.False(afterOffer);
        Assert.False(afterPoint);
    }

    [Theory]
    [InlineData(GuidePointTool.ToolId, """{ "at": "100,100", "say": "Click Next" }""")]
    [InlineData(GuideOfferTool.ToolId, """{ "step": "click Next" }""")]
    public async Task CompleteTaskDelegatesRemainingStepsWithoutChangingControl(string tool, string args)
    {
        var guide = new FakeGuide { Reply = new GuideReply(GuideOutcome.CompleteTask), OfferReply = GuideOfferOutcome.CompleteTask };
        await WithTools(async tools =>
        {
            tools.Guide = guide;
            tools.GuideActive = true;
            tools.PersonHasControl = true;
            var result = await tools.ExecuteAsync(tool, args, CancellationToken.None);
            Assert.Contains("remaining steps yourself", result.Output);
            Assert.Contains("Pause for a necessary decision", result.Output);
            Assert.Contains("only to the current task", result.Output);
            Assert.True(tools.PersonHasControl);
            return result;
        });
    }

    [Fact]
    public void TheGuideNeverAsksForTheSwitchInWords() =>
        Assert.Contains("never ask them to change it in words", System.Text.RegularExpressions.Regex.Replace(GuideRules.Prompt, @"\s+", " "));

    [Fact]
    public async Task ADeclinedOfferKeepsTheDesktopWithThePerson()
    {
        var guide = new FakeGuide { OfferReply = GuideOfferOutcome.Declined };
        var personHasIt = await WithTools(async tools =>
        {
            tools.Guide = guide;
            tools.GuideActive = true;
            tools.PersonHasControl = true;
            var offer = await tools.ExecuteAsync(GuideOfferTool.ToolId, """{ "step": "log in" }""", CancellationToken.None);
            Assert.Equal("No thanks", offer.Title);
            return tools.PersonHasControl;
        });
        Assert.True(personHasIt);
    }

    [Fact]
    public async Task QuestionsGoToTheGuidesBubble()
    {
        var guide = new FakeGuide();
        var result = await WithTools(tools =>
        {
            tools.Guide = guide;
            return tools.ExecuteAsync("question", """{ "question": "Which colour?", "options": [ { "label": "Blue", "description": "" }, { "label": "Black", "description": "" } ] }""", CancellationToken.None);
        });
        Assert.Equal("Which colour?", guide.Asked!.Question);
        Assert.Equal(2, guide.Asked.Options.Count);
        Assert.Contains("Blue", result.Output);
    }

    [Fact]
    public async Task AGuideChatGetsTheGuidesToolsAndNotTakeControl()
    {
        var (guideTools, normalTools) = await WithTools(tools => Task.FromResult((tools.SchemasFor(guide: true).Keys.ToHashSet(), tools.SchemasFor(guide: false).Keys.ToHashSet())));
        Assert.Contains(GuidePointTool.ToolId, guideTools);
        Assert.Contains(GuideOfferTool.ToolId, guideTools);
        Assert.Contains("question", guideTools);
        Assert.Contains("cu_mark", guideTools);
        Assert.DoesNotContain(TakeControlTool.ToolId, guideTools);
        Assert.DoesNotContain(GuidePointTool.ToolId, normalTools);
        Assert.DoesNotContain("question", normalTools);
        Assert.Contains(TakeControlTool.ToolId, normalTools);
    }

    [Theory]
    [InlineData("How much is the iPhone Duo?", "Guide: How much is the iPhone Duo?")]
    [InlineData("   ", "Guide: help")]
    [InlineData("I want to buy the cheapest laptop with at least sixteen gigabytes of memory please", "Guide: I want to buy the cheapest laptop with at least…")]
    public void AGuideChatIsNamedAfterTheQuestion(string question, string title) => Assert.Equal(title, GuideRules.ChatTitle(question));

    [Fact]
    public void TheGuideIsToldWhichScreenAndToAskWhenUnsure()
    {
        Assert.Contains("their own desktop (the main display)", GuideRules.ScreenNote(mainDisplay: true, "Admin Helper"));
        Assert.Contains("not yours", GuideRules.ScreenNote(mainDisplay: true, "Admin Helper"));
        Assert.Contains("Admin Helper's", GuideRules.ScreenNote(mainDisplay: false, "Admin Helper"));
        Assert.Contains("If it's unclear which screen, window or thing they mean, ask with the question tool rather than guessing", GuideRules.Prompt.ReplaceLineEndings(" ").Replace("  ", " "));
    }

    [Fact]
    public void AGuideFollowsThePersonToTheBotsScreenRatherThanMovingThemBack()
    {
        // 29 Nov 2026: told how to "go back to their desktop", a guide kept switching the person off its screen.
        var onBotScreen = GuideRules.ScreenNote(mainDisplay: false, "Website Tester");
        Assert.Contains("Guide them on this screen", onBotScreen);
        Assert.Contains("unless they ask you to", onBotScreen);
        Assert.DoesNotContain("To go back to their desktop", onBotScreen);
        Assert.Contains("they ask to see your desktop", GuideRules.ScreenNote(mainDisplay: true, "Website Tester"));
    }

    [Fact]
    public async Task AGuideStartsOnTheMainDisplay() =>
        Assert.True(await WithTools(tools => Task.FromResult(tools.GuideOnMainDisplay)));

    [Fact]
    public void ADrawingIsPutIntoWordsWithItsPlaceOnScreen()
    {
        // A circle round the Buy button, drawn as a loop of 24 points.
        var circle = Enumerable.Range(0, 25).Select(i => (X: 900 + 60 * Math.Cos(i * Math.PI / 12), Y: 160 + 25 * Math.Sin(i * Math.PI / 12))).ToList();
        Assert.Equal("circled the area 840,135 to 960,185 (centre 900,160)", GuideDrawing.Stroke(circle));
        // A straight line, ending where it points.
        var line = Enumerable.Range(0, 10).Select(i => (X: 300 + 12.0 * i, Y: 500 + 2.0 * i)).ToList();
        Assert.Equal("a line from 300,500 to 408,518", GuideDrawing.Stroke(line));
        // A tap of the pen.
        Assert.Equal("a dot at 50,60", GuideDrawing.Stroke([(50, 60)]));
        // A zig-zag back and forth over something.
        var scribble = new List<(double X, double Y)> { (100, 100), (200, 110), (100, 120), (200, 130), (100, 140), (200, 150) };
        Assert.StartsWith("a scribble over 100,100 to 200,150", GuideDrawing.Stroke(scribble));
        var said = GuideDrawing.Describe([circle, line])!;
        Assert.StartsWith("The person drew on the screen", said);
        Assert.Contains("1) circled the area", said);
        Assert.Contains("2) a line from", said);
        Assert.Null(GuideDrawing.Describe([]));
    }

    [Fact]
    public void TheGuideNeverPaysOrTypesSecrets()
    {
        Assert.Contains("never press Buy, Pay or Submit yourself", GuideRules.Prompt);
        Assert.Contains("Never type passwords, card numbers", GuideRules.Prompt);
        Assert.Contains("guide_point", GuideRules.Prompt);
        Assert.Contains("question tool", GuideRules.Prompt);
    }
}
