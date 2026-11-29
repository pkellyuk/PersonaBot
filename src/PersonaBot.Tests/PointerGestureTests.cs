using System.Runtime.CompilerServices;
using Automaton.Core.Services.ComputerUse;
using PersonaBot;
using Xunit;

public sealed class PointerGestureTests
{
    [Fact]
    public async Task HoldsButtonAcrossMovementAndReachesEdges()
    {
        var runtime = new Runtime(); var computer = new GuestComputer(runtime);
        await computer.PointerGestureAsync(new(20, 30), MouseButton.Left, Positions(), CancellationToken.None);
        Assert.Equal(new[] { "move:20,30", "Left:True", "move:40,50", "move:1279,799", "Left:False" }, runtime.Input.Events);
        Assert.Equal(new ScreenPoint(1279, 799), computer.GetCursorPosition());
    }
    [Fact]
    public async Task CancellationAlwaysReleasesHeldButton()
    {
        var runtime = new Runtime(); var computer = new GuestComputer(runtime);
        using var cancel = new CancellationTokenSource();
        var task = computer.PointerGestureAsync(new(20, 30), MouseButton.Left, Waiting(cancel.Token), cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal("Left:False", runtime.Input.Events.Last());
    }
    [Fact]
    public async Task AClickNotificationFailureStillReleasesTheGuestButton()
    {
        var runtime = new Runtime();
        var computer = new GuestComputer(runtime);
        computer.PointerClicked += _ => throw new InvalidOperationException();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            computer.PointerGestureAsync(new(20, 30), MouseButton.Left, Positions(), CancellationToken.None));
        Assert.Equal(new[] { "move:20,30", "Left:True", "Left:False" }, runtime.Input.Events);
    }
    private static async IAsyncEnumerable<ScreenPoint> Positions()
    {
        yield return new(40, 50); await Task.Yield(); yield return new(1500, 900);
    }
    private static async IAsyncEnumerable<ScreenPoint> Waiting([EnumeratorCancellation] CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token); yield break;
    }
    private sealed class Input : IGuestInput
    {
        public List<string> Events { get; } = [];
        public void MoveTo(ScreenPoint point) => Events.Add($"move:{point.X},{point.Y}");
        public void Button(MouseButton button, bool down) => Events.Add($"{button}:{down}");
        public void Wheel(bool positive, bool horizontal) { }
        public void PressKeys(string keys) { }
        public void TypeText(string text, Func<bool>? shouldStop) { }
    }
    private sealed class Runtime : IGuestRuntime
    {
        public Input Input { get; } = new();
        public IGuestInput CreateInput() => Input;
        public ScreenRect ScreenBounds => new(0, 0, 1280, 800);
        public string Description => "Test";
        public bool Restored => false;
        public IGuestShell Shell => throw new NotSupportedException();
        public ITextRecognizer? TextRecognizer => null;
        public event Action? DisplayReady { add { } remove { } }
        public bool SupportsCheckpoints => false;
        public int CpuCount => 1;
        public int MemoryMb => 1024;
        public Task StartAsync(Settings settings, CancellationToken token, SessionState? resume = null) => Task.CompletedTask;
        public Task<byte[]> CaptureAsync(CancellationToken token) => throw new NotSupportedException();
        public Task SuspendAsync(string tag, CancellationToken token) => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
        public Task DeleteCheckpointAsync(string tag) => Task.CompletedTask;
        public Task<IReadOnlyList<GuestCheckpoint>> ListCheckpointsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<GuestCheckpoint>>([]);
        public Task RestoreCheckpointAsync(string tag, CancellationToken token) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
