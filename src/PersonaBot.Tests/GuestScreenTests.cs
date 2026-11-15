using Automaton.Core.Services.ComputerUse;
using PersonaBot;
using Xunit;

/// <summary>XMEETING.md §3: the computer-use tools drive a screen, which need not be the machine's main display.</summary>
public sealed class GuestScreenTests
{
    [Fact]
    public void AComputerDrivesAScreenThatIsNotAMachine()
    {
        var screen = new Screen(1024, 768);
        var computer = new GuestComputer(screen);

        Assert.Equal(new ScreenRect(0, 0, 1024, 768), computer.GetVirtualDesktopBounds());
        Assert.Equal(new ScreenPoint(512, 384), computer.GetCursorPosition());

        computer.MoveTo(new(5000, 5000));

        Assert.Equal(new ScreenPoint(1023, 767), computer.GetCursorPosition());
        Assert.Equal(new[] { "move:1023,767" }, screen.Input.Events);
    }

    [Fact]
    public async Task TwoScreensKeepTheirOwnPictureAndPointer()
    {
        var first = new Screen(1280, 800, 1);
        var second = new Screen(1024, 768, 2);
        var one = new GuestComputer(first);
        var two = new GuestComputer(second);

        one.MoveTo(new(10, 20));
        two.MoveTo(new(30, 40));

        Assert.Equal(new[] { "move:10,20" }, first.Input.Events);
        Assert.Equal(new[] { "move:30,40" }, second.Input.Events);
        Assert.Equal(new byte[] { 1 }, await one.CaptureAsync(CancellationToken.None));
        Assert.Equal(new byte[] { 2 }, await two.CaptureAsync(CancellationToken.None));
    }

    [Fact]
    public void AMachineIsItsOwnMainScreen() => Assert.True(typeof(IGuestScreen).IsAssignableFrom(typeof(IGuestRuntime)));

    private sealed class Input : IGuestInput
    {
        public List<string> Events { get; } = [];
        public void MoveTo(ScreenPoint point) => Events.Add($"move:{point.X},{point.Y}");
        public void Button(MouseButton button, bool down) => Events.Add($"{button}:{down}");
        public void Wheel(bool positive, bool horizontal) { }
        public void PressKeys(string keys) { }
        public void TypeText(string text, Func<bool>? shouldStop) { }
    }

    private sealed class Screen(int width, int height, byte picture = 0) : IGuestScreen
    {
        public Input Input { get; } = new();
        public ScreenRect ScreenBounds => new(0, 0, width, height);
        public Task<byte[]> CaptureAsync(CancellationToken token) => Task.FromResult(new[] { picture });
        public IGuestInput CreateInput() => Input;
    }
}
