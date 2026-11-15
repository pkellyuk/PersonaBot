using PersonaBot;
using Xunit;

/// <summary>Take control / give back: while the person has the desktop, the bots may look but not touch.</summary>
public sealed class PersonControlTests
{
    private sealed class Shell : IGuestShell
    {
        public int Runs;
        public Task<string> ExecuteAsync(string script, CancellationToken token = default) { Runs++; return Task.FromResult("ok\nExit code: 0"); }
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }

    [Fact]
    public async Task TheBotsMouseAndKeyboardAreRefusedWhileThePersonHasControl()
    {
        var shell = new Shell();
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), shell);
        using (tools.Session)
        {
            var refused = new List<string?>();
            tools.InputRefused += refused.Add;
            tools.PersonHasControl = true;
            foreach (var (tool, args) in new[] { ("cu_click_at", """{"at":"0.5,0.5"}"""), ("cu_type", """{"text":"hello"}"""), ("cu_key", """{"key":"Enter"}""") })
            {
                var result = await tools.ExecuteAsync(tool, args, CancellationToken.None, chatId: "chat-1");
                Assert.Equal("The person has control", result.Title);
                Assert.Equal(GuestTools.PersonHasControlMessage, result.Output);
            }
            Assert.Equal(["chat-1", "chat-1", "chat-1"], refused);
            // Looking and the shell still work while the person has control.
            await tools.ExecuteAsync("bash", """{"command":"ls"}""", CancellationToken.None);
            Assert.Equal(1, shell.Runs);
            // Given back: input tools are no longer refused (refusal is the only thing that raises the event).
            tools.PersonHasControl = false;
            try { await tools.ExecuteAsync("cu_key", """{"key":"Enter"}""", CancellationToken.None, chatId: "chat-1"); }
            catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { /* the unstarted machine can't type; it was tried */ }
            Assert.Equal(3, refused.Count);
        }
    }

    [Fact]
    public async Task ABotCanTakeTheDesktopBackSayingWhy()
    {
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), new Shell());
        using (tools.Session)
        {
            Assert.Contains(TakeControlTool.ToolId, tools.Ids);
            Assert.Contains(TakeControlTool.ToolId, GuestTools.PersonHasControlMessage);
            Assert.False(GuestTools.UsesInput(TakeControlTool.ToolId));
            // Nothing in the app is listening: the bot is told to ask the person instead, and nothing changes.
            tools.PersonHasControl = true;
            var unheard = await tools.ExecuteAsync(TakeControlTool.ToolId, """{"reason":"finish the checkout test"}""", CancellationToken.None, chatId: "chat-1");
            Assert.Equal("Control not taken", unheard.Title);
            Assert.True(tools.PersonHasControl);
            // With the app listening, control comes back and the person is told who and why.
            var taken = new List<(string Reason, string? Chat)>();
            tools.ControlTakenBack += (reason, chat) => taken.Add((reason, chat));
            var result = await tools.ExecuteAsync(TakeControlTool.ToolId, """{"reason":"finish the checkout test"}""", CancellationToken.None, chatId: "chat-1");
            Assert.Equal("Control taken back", result.Title);
            Assert.False(tools.PersonHasControl);
            Assert.Equal([("finish the checkout test", (string?)"chat-1")], taken);
            // Already the bots': nothing to take, and no second notice.
            var again = await tools.ExecuteAsync(TakeControlTool.ToolId, """{"reason":"again"}""", CancellationToken.None, chatId: "chat-1");
            Assert.Equal("You have the desktop", again.Title);
            Assert.Single(taken);
            await Assert.ThrowsAsync<ArgumentException>(() => tools.ExecuteAsync(TakeControlTool.ToolId, """{"reason":" "}""", CancellationToken.None));
        }
    }
}
