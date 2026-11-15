using PersonaBot;
using Xunit;

/// <summary>
/// A bot that sends broken JSON (seen live: a Website Tester marking a checkout button sent
/// <c>{"at":"0.52",0.7…}</c>) gets an error it can fix; the chat doesn't stop.
/// </summary>
[Collection(SessionCollection.Name)]
public sealed class ToolArgumentsTests
{
    private const string Broken = """{"at":"0.52",0.71}""";

    [Fact]
    public void BrokenArgumentsAreKeptInTheHistoryAsEmpty()
    {
        Assert.Empty(ToolArguments.ForHistory("cu_mark", Broken));
        Assert.Empty(ToolArguments.ForHistory("cu_mark", "[1,2]"));
        Assert.Empty(ToolArguments.ForHistory("cu_mark", ""));
        Assert.Equal("0.5,0.5", ToolArguments.ForHistory("cu_click_at", """{"at":"0.5,0.5"}""")["at"].ToString());
    }

    [Fact]
    public async Task TheBotIsToldWhatWasWrongAndWhatItSent()
    {
        var runtime = new QemuRuntime(Path.GetTempPath());
        await using (runtime)
        {
            var tools = new GuestTools(new GuestComputer(runtime), new NoShell());
            using (tools.Session)
            {
                var error = await Assert.ThrowsAsync<ArgumentException>(() => tools.ExecuteAsync("cu_mark", Broken, CancellationToken.None));
                Assert.Contains("cu_mark didn't run", error.Message);
                Assert.Contains(Broken, error.Message);
                Assert.Contains("\"at\":\"0.42,0.71\"", error.Message);
            }
        }
        var longArguments = "{" + new string('x', 1000);
        Assert.Contains("…", ToolArguments.Invalid("bash", longArguments, "bad"));
        Assert.DoesNotContain(longArguments, ToolArguments.Invalid("bash", longArguments, "bad"));
    }

    private sealed class NoShell : IGuestShell
    {
        public Task<string> ExecuteAsync(string script, CancellationToken token = default) => Task.FromResult("Exit code: 0");
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }
}
