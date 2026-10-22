using System.Runtime.Versioning;

namespace Automaton.Core.Services.ComputerUse.VirtualBox;

/// <summary>
/// Thrown when the model reaches for the VPS's mouse or keyboard while Operator has control of it.
/// The message is what the model reads.
/// </summary>
public sealed class VpsOperatorControlException : InvalidOperationException
{
    public VpsOperatorControlException()
        : base("Operator has taken control of the VPS: its mouse and keyboard are his until he gives it back. " +
               "Screenshots (cu_grid, cu_screenshot) still work if you want to watch. Do not retry: end your turn now - " +
               "you will get a message the moment he gives it back.")
    {
    }
}

/// <summary>
/// The VPS's input, refused while Operator has control (XVPS.md §4.4). Every mouse and keyboard call
/// goes through here, so no computer-use tool can slip past it.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class OperatorGuardedInput : IComputerInput
{
    private readonly IComputerInput _inner;
    private readonly VirtualBoxVps _vps;

    public OperatorGuardedInput(IComputerInput inner, VirtualBoxVps vps)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _vps = vps ?? throw new ArgumentNullException(nameof(vps));
    }

    public void MoveTo(ScreenPoint point)
    {
        Guard("move");
        _inner.MoveTo(point);
    }

    public void Click(ScreenPoint point, MouseButton button = MouseButton.Left, int count = 1)
    {
        Guard("click");
        _inner.Click(point, button, count);
    }

    public void Drag(ScreenPoint from, ScreenPoint to, MouseButton button = MouseButton.Left, PointerPath? path = null, TimeSpan? duration = null)
    {
        Guard("drag");
        _inner.Drag(from, to, button, path, duration);
    }

    public void Scroll(ScreenPoint point, int notches, bool horizontal = false)
    {
        Guard("scroll");
        _inner.Scroll(point, notches, horizontal);
    }

    public void TypeText(string text, Func<bool>? shouldStop = null)
    {
        Guard("typing");
        _inner.TypeText(text, () => _vps.OperatorHasControl || (shouldStop?.Invoke() ?? false));
    }

    public void PressKeys(string keys)
    {
        Guard("key press");
        _inner.PressKeys(keys);
    }

    /// <summary>Not input: where the model last put the pointer. Allowed while Operator has control.</summary>
    public ScreenPoint GetCursorPosition() => _inner.GetCursorPosition();

    private void Guard(string what)
    {
        if (_vps.OperatorHasControl)
        {
            _vps.RefuseInputForOperator(what);
        }
    }
}
