using Automaton.Core.Interfaces;
using Automaton.Core.Services.ComputerUse;
using PersonaBot;
using Xunit;

/// <summary>
/// Bots working in the background: what a finished bot's last reply becomes as news (it needs you when it asks
/// something, else it's done), and a chat reopened again and again without running keeps one "reopened" note,
/// not a pile of them.
/// </summary>
public sealed class BackgroundBotTests
{
    [Fact]
    public void AReplyThatAsksSomethingNeedsThePerson()
    {
        var (kind, line) = PersonaBotView.BotNewsFor(
            "I tested the checkout three times. The member discount never applies: the total stays at £414. **Shall I write it up as a defect, or keep digging into the membership toggle?**");
        Assert.Equal(PersonaBotView.BotNewsKind.NeedsYou, kind);
        Assert.Equal("Shall I write it up as a defect, or keep digging into the membership toggle?", line);
    }

    [Fact]
    public void AReplyThatJustReportsIsDone()
    {
        var (kind, line) = PersonaBotView.BotNewsFor("Deleted 8 empty folders. What's left is KPI, PaymentReport and Drafts.");
        Assert.Equal(PersonaBotView.BotNewsKind.Done, kind);
        Assert.Equal("Deleted 8 empty folders.", line);
        Assert.Equal(PersonaBotView.BotNewsKind.Done, PersonaBotView.BotNewsFor(null).Kind);
        // A question early on, answered by the end, isn't one for the person.
        var long_ = "Was it the toggle? " + string.Concat(Enumerable.Repeat("I checked every step and the totals all match now. ", 8));
        Assert.Equal(PersonaBotView.BotNewsKind.Done, PersonaBotView.BotNewsFor(long_).Kind);
    }

    [Fact]
    public void ALongLineIsCutShort()
    {
        var (_, line) = PersonaBotView.BotNewsFor(new string('a', 400) + ".");
        Assert.True(line.Length <= 140);
        Assert.EndsWith("…", line);
    }

    private sealed class Screen : IGuestScreen
    {
        public ScreenRect ScreenBounds => new(0, 0, 640, 400);
        public Task<byte[]> CaptureAsync(CancellationToken token) => Task.FromResult(Array.Empty<byte>());
        public IGuestInput CreateInput() => new Input();

        private sealed class Input : IGuestInput
        {
            public void MoveTo(ScreenPoint point) { }
            public void Button(MouseButton button, bool down) { }
            public void Wheel(bool positive, bool horizontal) { }
            public void PressKeys(string keys) { }
            public void TypeText(string text, Func<bool>? shouldStop) { }
        }
    }

    private sealed class Shell : IGuestShell
    {
        public Task<string> ExecuteAsync(string script, CancellationToken token = default) => Task.FromResult("Exit code: 0");
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }

    [Fact]
    public void AChatReopenedAgainAndAgainKeepsOneReopenedNote()
    {
        using var tools = new GuestTools(new GuestComputer(new Screen()), new Shell());
        var state = new SessionState
        {
            History = [new Message { Id = "1", Role = "user", Content = "Test the checkout" }, new Message { Id = "2", Role = "assistant", Content = "On it." }]
        };
        const string note = "The operator reopened this conversation.";
        for (var opened = 0; opened < 4; opened++)
        {
            using var chat = new TestingChat(new Settings { Model = "fixture" }, tools);
            chat.Restore(state, reopenNote: note);
            var next = new SessionState();
            chat.Capture(next);
            state = next;
        }
        Assert.Single(state.PendingInstructions, m => m.Content == note);
    }
}
