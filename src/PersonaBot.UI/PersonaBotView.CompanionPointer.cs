using System.Diagnostics;
using System.Runtime.CompilerServices;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private readonly ConditionalWeakTable<IGuestScreen, CompanionPointerState> _companionPointers = new();

    public CompanionPointer? ReadCompanionPointer(IGuestScreen screen) =>
        _companionPointers.TryGetValue(screen, out var state) ? state.Read() : null;

    private void TrackCompanionPointer(IGuestScreen screen, ScreenPoint point, bool click)
    {
        var bounds = screen.ScreenBounds;
        var x = Math.Clamp((point.X - bounds.X) / (float)Math.Max(1, bounds.Width - 1), 0, 1);
        var y = Math.Clamp((point.Y - bounds.Y) / (float)Math.Max(1, bounds.Height - 1), 0, 1);
        _companionPointers.GetValue(screen, static _ => new()).Update(x, y, click);
    }

    private sealed class CompanionPointerState
    {
        private readonly object _gate = new();
        private CompanionPointer _pointer;
        private long _clicked;
        private int _clickId;

        public CompanionPointer Read()
        {
            lock (_gate) return Stopwatch.GetElapsedTime(_clicked) < TimeSpan.FromSeconds(1) ? _pointer
                : new(_pointer.X, _pointer.Y);
        }

        public void Update(float x, float y, bool click)
        {
            lock (_gate)
            {
                _pointer = _pointer with { X = x, Y = y };
                if (!click) return;
                _clicked = Stopwatch.GetTimestamp();
                _pointer = new(x, y, x, y, ++_clickId);
            }
        }
    }
}
