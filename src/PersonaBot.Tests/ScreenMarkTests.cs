using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Services.ComputerUse;
using PersonaBot;
using Xunit;

/// <summary>cu_mark: bots point things out with boxes, circles, arrows, highlights, underlines, pen and labels over the person's view.</summary>
public sealed class ScreenMarkTests
{
    private static readonly ScreenRect Screen = new(0, 0, 1601, 901);

    private static IReadOnlyList<ScreenMark> Parse(object marks) => ScreenMarkParser.Parse(JsonSerializer.SerializeToElement(marks), Screen);

    [Theory]
    [InlineData("0.5,0.5", 800, 450)]
    [InlineData("25%,50%", 400, 450)]
    [InlineData("1200,300", 1200, 300)]
    [InlineData("0,1", 0, 900)]
    [InlineData("5000,-20", 1600, 0)]
    public void PositionsAreFractionsPercentagesOrPixels(string text, double x, double y)
    {
        Assert.Equal((x, y), ScreenMarkParser.Point(text, Screen));
    }

    [Theory]
    [InlineData("half,way")]
    [InlineData("0.5")]
    [InlineData("NaN,1")]
    public void BadPositionsAreRefused(string text)
    {
        Assert.Throws<ArgumentException>(() => ScreenMarkParser.Point(text, Screen));
    }

    [Fact]
    public void EveryKindParsesWithItsDefaults()
    {
        var marks = Parse(new object[]
        {
            new { kind = "box", at = "0.1,0.1", to = "0.2,0.2", text = "This total" },
            new { kind = "circle", at = "0.3,0.3", to = "0.4,0.4", color = "green" },
            new { kind = "arrow", at = "0.9,0.9", to = "0.5,0.5" },
            new { kind = "highlight", at = "0.1,0.6", to = "0.6,0.65" },
            new { kind = "underline", at = "0.1,0.7", to = "0.6,0.72", color = "blue" },
            new { kind = "pen", points = "0.1,0.8 0.2,0.85 0.3,0.8" },
            new { kind = "label", at = "0.7,0.1", text = "Click here next" }
        });
        Assert.Equal([ScreenMarkKind.Box, ScreenMarkKind.Circle, ScreenMarkKind.Arrow, ScreenMarkKind.Highlight, ScreenMarkKind.Underline, ScreenMarkKind.Pen, ScreenMarkKind.Label], marks.Select(m => m.Kind));
        Assert.Equal(ScreenMarkParser.Colours["red"], marks[0].Colour);
        Assert.Equal(ScreenMarkParser.Colours["yellow"], marks[3].Colour);
        Assert.Equal(ScreenMarkParser.Colours["green"], marks[1].Colour);
        Assert.Equal("This total", marks[0].Text);
        Assert.Equal(3, marks[5].Points.Count);
        Assert.Equal((1440d, 810d), marks[2].Points[0]);
    }

    [Theory]
    [InlineData("""[{"kind":"star","at":"0.1,0.1"}]""")]
    [InlineData("""[{"kind":"box","at":"0.1,0.1"}]""")]
    [InlineData("""[{"kind":"label","at":"0.1,0.1"}]""")]
    [InlineData("""[{"kind":"pen","points":"0.1,0.1"}]""")]
    [InlineData("""[{"kind":"box","at":"0.1,0.1","to":"0.2,0.2","color":"pink"}]""")]
    [InlineData("""{"kind":"box"}""")]
    public void BadMarksAreRefusedWithAReason(string json)
    {
        var error = Assert.Throws<ArgumentException>(() => ScreenMarkParser.Parse(JsonDocument.Parse(json).RootElement, Screen));
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    [Fact]
    public void AtMostTwentyMarks()
    {
        var many = Enumerable.Repeat(new { kind = "label", at = "0.5,0.5", text = "x" }, 21).ToArray();
        Assert.Throws<ArgumentException>(() => Parse(many));
        Assert.Equal(20, Parse(many.Take(20).ToArray()).Count);
    }

    [Fact]
    public async Task TheToolShowsReplacesKeepsAndClears()
    {
        var shown = new List<(int Count, bool Replace)>();
        var tool = new MarkTool(() => Screen, (marks, replace) => shown.Add((marks.Count, replace)));
        var one = JsonSerializer.Serialize(new { marks = new[] { new { kind = "box", at = "0.1,0.1", to = "0.2,0.2" } } });
        await tool.ExecuteAsync(one, new ToolContext());
        await tool.ExecuteAsync(JsonSerializer.Serialize(new { marks = new[] { new { kind = "label", at = "0.5,0.5", text = "and here" } }, keep = true }), new ToolContext());
        var cleared = await tool.ExecuteAsync("""{"marks":[]}""", new ToolContext());
        Assert.Equal([(1, true), (1, false), (0, true)], shown);
        Assert.Contains("Cleared", cleared.Output);
        Assert.Equal("array", tool.Parameters.Properties["marks"].Type);
        Assert.Contains("arrow", tool.Parameters.Properties["marks"].Items!.Properties["kind"].Enum!);
    }

    [Fact]
    public async Task EveryBotHasTheToolAndIsToldToUseIt()
    {
        var runtime = new QemuRuntime(Path.GetTempPath());
        await using (runtime)
        {
            var tools = new GuestTools(new GuestComputer(runtime), new NoShell());
            using (tools.Session)
            {
                Assert.Contains("cu_mark", tools.Ids);
                IReadOnlyList<ScreenMark>? received = null;
                tools.MarksChanged += (marks, _) => received = marks;
                await tools.ExecuteAsync("cu_mark", JsonSerializer.Serialize(new { marks = new[] { new { kind = "circle", at = "0.4,0.4", to = "0.6,0.6" } } }), CancellationToken.None);
                Assert.Single(received!);
                // Fractions are of the running machine's screen.
                Assert.Equal((0.4 * 1279, 0.4 * 799), received![0].Points[0]);
            }
        }
        foreach (var persona in DefaultPersonas.All)
            Assert.Contains("cu_mark", GuestProfile.QemuTinyCore.BuildSystemPrompt(persona, DefaultPersonas.All));
        Assert.Equal("Pointing something out on the screen", ActivityText.ForTool("cu_mark", "{}"));
    }

    private sealed class NoShell : IGuestShell
    {
        public Task<string> ExecuteAsync(string script, CancellationToken token = default) => Task.FromResult("Exit code: 0");
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }
}
