using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Streaming;
using PersonaBot;
using Xunit;

/// <summary>The status line above the desktop: what the persona is doing, in about ten words.</summary>
public sealed class ActivityTests
{
    [Theory]
    [InlineData("I'm checking tax year 2026. Then I'll total it.", "I'm checking tax year 2026.")]
    [InlineData("**Opening** the `bank` site now", "Opening the bank site now")]
    [InlineData("\n\n- I'll start with the receipts folder:\nthen more", "I'll start with the receipts folder")]
    [InlineData("I am going to read every single statement from the last two years carefully", "I am going to read every single statement from the…")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void RepliesBecomeShortStatusLines(string? reply, string? expected)
    {
        Assert.Equal(expected, ActivityText.FromReply(reply));
    }

    [Fact]
    public void ToolsDescribeTheStepWhenThePersonaSaysNothing()
    {
        Assert.Equal("Running: npm test", ActivityText.ForTool("bash", JsonSerializer.Serialize(new { command = "npm test\nnpm run lint" })));
        Assert.Equal("Reading statement.csv", ActivityText.ForTool("read", JsonSerializer.Serialize(new { path = "/home/accountant/books/statement.csv" })));
        Assert.Equal("Clicking on the screen", ActivityText.ForTool("cu_click", "{}"));
        Assert.Equal("Looking at the screen", ActivityText.ForTool("cu_grid", "not json"));
        Assert.Equal("Using something", ActivityText.ForTool("something", null));
        Assert.True(ActivityText.ForTool("bash", JsonSerializer.Serialize(new { command = string.Join(' ', Enumerable.Repeat("word", 30)) })).Split(' ').Length <= ActivityText.MaxWords);
    }

    private sealed class ScriptedProvider(Queue<AIResponse> responses) : IAIProvider
    {
        public string Id => "activity-fixture";
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null) => Task.FromResult(responses.Dequeue());
    }

    private sealed class QuietShell : IGuestShell
    {
        public Task<string> ExecuteAsync(string script, CancellationToken token = default) => Task.FromResult("ok\nExit code: 0");
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }

    [Fact]
    public async Task TheChatReportsNarrationThenToolsThenItsAnswer()
    {
        var responses = new Queue<AIResponse>();
        responses.Enqueue(new AIResponse { Text = "I'm checking tax year 2026.", ToolCalls = [new ToolCallRequest { Id = "1", Tool = "bash", Arguments = "{\"command\":\"ls\"}" }] });
        responses.Enqueue(new AIResponse { Text = "", ToolCalls = [new ToolCallRequest { Id = "2", Tool = "bash", Arguments = "{\"command\":\"cat totals.csv\"}" }] });
        responses.Enqueue(new AIResponse { Text = "All receipts reconcile. Total £1,204." });
        var seen = new List<string>();
        var runtime = new QemuRuntime(Path.GetTempPath());
        await using (runtime)
        {
            var tools = new GuestTools(new GuestComputer(runtime), new QuietShell());
            using (tools.Session)
            {
                using var chat = new TestingChat(new Settings { Model = "fixture" }, tools, new ScriptedProvider(responses));
                chat.ActivityChanged += seen.Add;
                await chat.RunAsync("Do the books", (_, _) => { }, CancellationToken.None);
            }
        }
        Assert.Equal(["Thinking…", "I'm checking tax year 2026.", "Running: cat totals.csv", "All receipts reconcile."], seen);
        Assert.Contains("status line above the desktop", GuestProfile.QemuTinyCore.SystemPrompt);
        // Every bot is told to work where the person can see it.
        foreach (var persona in DefaultPersonas.All)
        {
            var prompt = GuestProfile.QemuTinyCore.BuildSystemPrompt(persona, DefaultPersonas.All);
            Assert.Contains("PersonaBot is visual collaboration", prompt);
            Assert.Contains("never fetch web pages with curl or wget", prompt);
            Assert.Contains("terminal window on the desktop", prompt);
            // No loophole for doing the work silently.
            Assert.DoesNotContain("silent bash", prompt);
        }
    }
}
