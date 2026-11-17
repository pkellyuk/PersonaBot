using System.Diagnostics;
using System.Numerics;

namespace PersonaBot.Mascot;

/// <summary>
/// Keeps a bot with the AI's pointer while the AI works (<see cref="PersonaBotView.AiActed"/>): beside it, pointing at
/// it, poking when it clicks and tapping away when it types, so the person sees the bot doing the work rather than a
/// pointer moving by itself. For a couple of seconds after the AI's last move the bot is the AI's; then its owner
/// (the companion, or Guide Me) has it back.
/// </summary>
public sealed class AiFollow : IDisposable
{
    /// <summary>How long after the AI's last action the bot stays with its pointer.</summary>
    public const long HoldMilliseconds = 2500;

    private readonly MascotLayer _layer;
    private readonly Func<PersonaBotView?> _view;
    private readonly Func<MascotActor?> _bot;
    private (double X, double Y)? _at;
    private long _lastAt;
    private bool _disposed;

    /// <param name="view">The view whose screen is on show: only its AI counts.</param>
    /// <param name="bot">The bot to act it out, at the moment of the action.</param>
    public AiFollow(MascotLayer layer, Func<PersonaBotView?> view, Func<MascotActor?> bot)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(bot);
        _layer = layer;
        _view = view;
        _bot = bot;
        PersonaBotView.AiActed += OnActed;
    }

    /// <summary>Whether the AI has acted in the last couple of seconds.</summary>
    public bool Active => _at != null && Environment.TickCount64 - _lastAt < HoldMilliseconds;

    /// <summary>Where the AI's pointer is on the layer, or null when it isn't on show.</summary>
    public Vector2? Pointer =>
        _at is { } at && _view() is { } view && view.GuestToVisual(at.X, at.Y, _layer) is { } p ? new Vector2((float)p.X, (float)p.Y) : null;

    private void OnActed(PersonaBotView view, PersonaBotView.AiAction action)
    {
        if (_disposed || !ReferenceEquals(view, _view())) return;
        _at = (action.X, action.Y);
        _lastAt = Environment.TickCount64;
        if (action.Kind == "move" || _bot() is not { } bot) return;
        Trace.WriteLine($"AiFollow: the AI {action.Kind}ed at {action.X:0},{action.Y:0}; {bot.Name} acts it out");
        if (action.Kind == "click") bot.Press(Pointer);
        else if (action.Kind == "type") bot.TypeFor(1.1f);
    }

    /// <summary>
    /// While the AI is active, puts <paramref name="bot"/> just below and to one side of its pointer (so it doesn't cover
    /// what's being clicked), pointing at it; true when it did, false when the bot is its owner's.
    /// </summary>
    public bool Drive(MascotActor bot)
    {
        ArgumentNullException.ThrowIfNull(bot);
        if (!Active || Pointer is not { } p)
        {
            // Not on the desktop just now, but busy (code, commands, reading, thinking): it acts that out where it is.
            if (_view() is { WorkNow: { } work }) bot.AtWork(work);
            return false;
        }
        var width = (float)_layer.Bounds.Width;
        var height = (float)_layer.Bounds.Height;
        var side = p.X > width * 0.5f ? -1 : 1;
        var spot = p + new Vector2(side * bot.Height * 0.8f, bot.Height * 0.45f);
        spot.X = Math.Clamp(spot.X, bot.Height * 0.5f, Math.Max(bot.Height * 0.5f, width - bot.Height * 0.5f));
        spot.Y = Math.Clamp(spot.Y, bot.Height * 0.7f, Math.Max(bot.Height * 0.7f, height - bot.Height * 0.5f));
        bot.Goal = spot;
        bot.PointTarget = p;
        bot.LookAt = p;
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        PersonaBotView.AiActed -= OnActed;
    }
}
