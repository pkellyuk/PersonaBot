using System.Threading.Channels;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private Channel<ScreenPoint>? _pointerGesture;
    private async Task BeginPointerAsync(ScreenPoint point, MouseButton button)
    {
        if (_humanComputer == null || _closing || _pointerGesture != null || _screen.Annotating) return;
        var gesture = Channel.CreateBounded<ScreenPoint>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
        _pointerGesture = gesture; _pendingHover = null;
        await _manualInput.WaitAsync();
        try
        {
            if (_closing) return;
            _send.IsEnabled = false;
            // Keep the action lock for the whole held gesture, without changing the AI pause state.
            var execute = () => Task.Run(() => _humanComputer.PointerGestureAsync(point, button, gesture.Reader.ReadAllAsync(), _lifetime.Token));
            if (_chat != null) await _chat.Control.OperatorActAsync(execute, _lifetime.Token);
            else await execute();
            _chat?.NotifyOperatorInteraction();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetStatus("Guest pointer: " + ex.Message); }
        finally
        {
            gesture.Writer.TryComplete();
            if (ReferenceEquals(_pointerGesture, gesture)) _pointerGesture = null;
            _manualInput.Release();
            _send.IsEnabled = !_preview && !_closing && _chat != null && (_run == null || _pauseReady);
        }
    }
}
