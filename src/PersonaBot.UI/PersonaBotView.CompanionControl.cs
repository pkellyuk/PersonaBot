using Avalonia.Threading;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private CancellationTokenSource? _phoneControl;

    public CompanionControl TakeCompanionControl(CompanionChatKey? key)
    {
        if (_phoneControl != null) throw new InvalidOperationException(Loc.Text("A phone already has control of this VM."));
        if (_tools == null || CompanionScreen(key) is not { } screen)
            throw new InvalidOperationException(Loc.Text("The selected display is unavailable."));
        var tools = _tools;
        var lease = new CancellationTokenSource();
        _phoneControl = lease;
        _pointerGesture?.Writer.TryComplete();
        _pendingHover = null;
        tools.PhoneHasControl = true;
        const string taken = "The person is controlling the desktop from their phone. Your mouse and keyboard are paused until they give control back.";
        _chat?.QueueInstruction(taken);
        TellBackground(taken);
        UpdateDesktopCursor();
        ShowControlState();
        return new(screen, lease.Token, () => Dispatcher.UIThread.InvokeAsync(() =>
            {
                try { return ReferenceEquals(CompanionScreen(key), screen) && ReferenceEquals(_tools, tools); }
                catch (InvalidOperationException) { return false; }
            }).GetTask(),
            () => Dispatcher.UIThread.InvokeAsync(() =>
            {
                tools.PhoneHasControl = false;
                lease.Dispose();
                if (!ReferenceEquals(_phoneControl, lease)) return;
                _phoneControl = null;
                UpdateDesktopCursor();
                _desktopState.Text = _frozen ? Loc.Text("FROZEN") : _pauseReady ? Loc.Text("AI PAUSED · LIVE") : Loc.TextFor("desktop state", "LIVE");
                _desktopState.Foreground = Brush(_frozen || _pauseReady ? "#FBBF24" : "#34D399");
                ShowControlState();
                if (BotsMustNotTouch) return;
                const string released = "The person gave back phone control. Check the desktop before continuing.";
                _chat?.QueueInstruction(released);
                TellBackground(released);
            }).GetTask(),
            key == null ? (x, y) => Dispatcher.UIThread.Post(() => NotePersonClicked(x, y)) : null);
    }
}

public sealed record CompanionControl(IGuestScreen Screen, CancellationToken Revoked,
    Func<Task<bool>> IsCurrent, Func<Task> Release, Action<int, int>? Click = null);
