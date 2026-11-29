using System.Threading.Channels;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private Channel<ScreenPoint>? _pointerGesture;
    private async Task BeginPointerAsync(ScreenPoint point, MouseButton button)
    {
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.BeginPointerAsync enter: {button} at {point.X},{point.Y} on {_persona.Id}");
        if (_humanComputer is not { } computer || _closing || _pointerGesture != null || _screen.Annotating)
        {
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.BeginPointerAsync: skipped (computer={_humanComputer != null}, closing={_closing}, gesture in progress={_pointerGesture != null}, annotating={_screen.Annotating})");
            return;
        }
        if (!PersonCanUseDesktop)
        {
            System.Diagnostics.Trace.WriteLine("PersonaBotView.BeginPointerAsync: the person does not have control; nudging them to take it");
            NudgeTakeControl();
            return;
        }
        // A guide waiting for the person to do a step hears the click.
        NotePersonClicked(point.X, point.Y);
        var chat = _chat;
        var gesture = Channel.CreateBounded<ScreenPoint>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
        _pointerGesture = gesture; _pendingHover = null;
        await _manualInput.WaitAsync();
        try
        {
            Task Execute()
            {
                if (_closing || !PersonCanUseDesktop || !ReferenceEquals(computer, _humanComputer) || !ReferenceEquals(chat, _chat))
                {
                    System.Diagnostics.Trace.WriteLine("PersonaBotView.BeginPointerAsync: desktop target or control changed while waiting for input; gesture dropped");
                    return Task.CompletedTask;
                }
                return Task.Run(() => computer.PointerGestureAsync(point, button, gesture.Reader.ReadAllAsync(), _lifetime.Token));
            }
            // Keep the action lock for the whole held gesture, without changing the AI pause state.
            if (chat != null) await chat.Control.OperatorActAsync(Execute, _lifetime.Token);
            else await Execute();
            chat?.NotifyOperatorInteraction();
        }
        catch (OperationCanceledException) { System.Diagnostics.Trace.WriteLine("PersonaBotView.BeginPointerAsync: gesture cancelled"); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"PersonaBotView.BeginPointerAsync: {button} gesture failed: {ex.GetType().Name}: {ex.Message}"); SetStatus(Loc.Format("Guest pointer: {0}", ex.Message)); }
        finally
        {
            gesture.Writer.TryComplete();
            if (ReferenceEquals(_pointerGesture, gesture)) _pointerGesture = null;
            _manualInput.Release();
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.BeginPointerAsync exit: {button} gesture finished");
        }
    }
}
