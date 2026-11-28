using System.Threading.Channels;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private Channel<ScreenPoint>? _pointerGesture;
    private async Task BeginPointerAsync(ScreenPoint point, MouseButton button)
    {
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.BeginPointerAsync enter: {button} at {point.X},{point.Y} on {_persona.Id}");
        if (_humanComputer == null || _closing || _pointerGesture != null || _screen.Annotating)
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
        var gesture = Channel.CreateBounded<ScreenPoint>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
        _pointerGesture = gesture; _pendingHover = null;
        await _manualInput.WaitAsync();
        try
        {
            if (_closing)
            {
                System.Diagnostics.Trace.WriteLine("PersonaBotView.BeginPointerAsync: closing while waiting for the input lock; gesture dropped");
                return;
            }
            _send.IsEnabled = false;
            // Keep the action lock for the whole held gesture, without changing the AI pause state.
            var execute = () => Task.Run(() => _humanComputer.PointerGestureAsync(point, button, gesture.Reader.ReadAllAsync(), _lifetime.Token));
            if (_chat != null) await _chat.Control.OperatorActAsync(execute, _lifetime.Token);
            else await execute();
            _chat?.NotifyOperatorInteraction();
        }
        catch (OperationCanceledException) { System.Diagnostics.Trace.WriteLine("PersonaBotView.BeginPointerAsync: gesture cancelled"); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"PersonaBotView.BeginPointerAsync: {button} gesture failed: {ex.GetType().Name}: {ex.Message}"); SetStatus(Loc.Format("Guest pointer: {0}", ex.Message)); }
        finally
        {
            gesture.Writer.TryComplete();
            if (ReferenceEquals(_pointerGesture, gesture)) _pointerGesture = null;
            _manualInput.Release();
            UpdateSendEnabled();
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.BeginPointerAsync exit: {button} gesture finished");
        }
    }
}
