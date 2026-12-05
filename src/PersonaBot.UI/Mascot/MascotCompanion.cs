using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace PersonaBot.Mascot;

/// <summary>
/// The open persona's bot as a companion, as on the website: it hovers beside the pointer, and when the pointer comes
/// near a control with a tooltip it turns, points at it and says what it does. It dresses as whichever persona is
/// open, and when that changes, the old bot flies off and the new one flies in. It steps aside while a tour runs.
/// </summary>
public sealed class MascotCompanion
{
    private readonly MascotLayer _layer;
    private readonly Visual _root;
    private readonly Func<Persona?> _persona;
    private TopLevel? _top;
    private MascotActor? _bot;
    private string? _dressedAs;
    private Vector2 _pointer;
    private bool _pointerIn;
    private float _time;
    private float _movedAt = -10;
    private float _scannedAt = -10;
    private float _personaCheckedAt = -10;
    private int _side = -1;
    private Control? _target;
    private readonly List<Control> _tipped = [];

    /// <summary>How close (pixels) the pointer must come to a control for the bot to talk about it.</summary>
    public const float Reach = 60;

    /// <param name="view">The view on show: while its AI works the mouse and keyboard, the bot goes with the AI's pointer.</param>
    public MascotCompanion(MascotLayer layer, Visual root, Func<Persona?> persona, Func<PersonaBotView?>? view = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(persona);
        _layer = layer;
        _root = root;
        _persona = persona;
        // Helpful only: a quiet bot stays in its corner (it still turns to watch the AI's pointer).
        if (view != null) _ai = new AiFollow(layer, view, () => Quiet ? null : _bot);
    }

    private readonly AiFollow? _ai;

    /// <summary>Thinking about what it saw (Helpful mode's observer): hand to chin, "Hmm…", staying near the pointer.</summary>
    public bool Thinking { get; set; }

    /// <summary>Making a remark in the observer's bubble: it stays near the pointer and doesn't talk about controls.</summary>
    public bool Remarking { get; set; }

    private Vector2? _remarkSpot;
    private Vector2? _readingSpot;

    public bool Running { get; private set; }

    /// <summary>
    /// Quiet (Bot control): the bot stays in its corner, turned to watch the pointer, and doesn't follow, point or talk.
    /// </summary>
    public bool Quiet { get; set; }

    /// <summary>The companion's bot, while running.</summary>
    public MascotActor? Bot => _bot;

    public void Start()
    {
        if (Running) return;
        if (_layer.Broken)
        {
            Trace.WriteLine("MascotCompanion.Start: the bots were taken away after errors this run; not started");
            return;
        }
        _top = TopLevel.GetTopLevel(_layer);
        if (_top == null)
        {
            Trace.WriteLine("MascotCompanion.Start: the layer isn't in a window yet; not started");
            return;
        }
        Trace.WriteLine("MascotCompanion.Start enter");
        Running = true;
        // Every pointer move in the window, even ones a control handles (the layer itself only hits on bots).
        _top.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        _top.AddHandler(InputElement.PointerExitedEvent, OnPointerExited, RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
        _layer.Frame += OnFrame;
        Dress();
        Trace.WriteLine($"MascotCompanion.Start exit: {_bot?.Name ?? "no bot"}");
    }

    public void Stop()
    {
        if (!Running) return;
        Trace.WriteLine($"MascotCompanion.Stop enter: {_bot?.Name ?? "no bot"}");
        Running = false;
        _top?.RemoveHandler(InputElement.PointerMovedEvent, OnPointerMoved);
        _top?.RemoveHandler(InputElement.PointerExitedEvent, OnPointerExited);
        _layer.Frame -= OnFrame;
        SetTarget(null);
        if (_bot is { } bot) _ = FlyOffAsync(bot);
        _bot = null;
        _dressedAs = null;
        Trace.WriteLine("MascotCompanion.Stop exit");
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var p = e.GetPosition(_layer);
        _pointer = new Vector2((float)p.X, (float)p.Y);
        _pointerIn = true;
        _movedAt = _time;
    }

    private void OnPointerExited(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(e.Source, _top)) return;
        _pointerIn = false;
        Trace.WriteLine("MascotCompanion: the pointer left the window");
    }

    /// <summary>A bot for the open persona, flying in from the right; the last one, if different, flies off.</summary>
    private void Dress()
    {
        var persona = _persona();
        var key = persona == null ? "accountant" : persona.Id + "|" + persona.Avatar + "|" + persona.Colour;
        if (key == _dressedAs && _bot != null) return;
        Trace.WriteLine($"MascotCompanion.Dress: {_dressedAs ?? "nobody"} -> {key}");
        if (_bot is { } old) _ = FlyOffAsync(old);
        _dressedAs = key;
        var width = (float)Math.Max(_layer.Bounds.Width, 400);
        var height = (float)Math.Max(_layer.Bounds.Height, 300);
        var model = new MascotModel(MascotModel.OutfitFor(persona?.Avatar ?? "accountant"), MascotModel.ParseColour(persona?.Colour));
        _bot = _layer.Add(persona?.Name ?? "Accountant", model, new Vector2(width + 120, height * 0.4f));
        if (!Quiet) _bot.SayNow(persona == null ? Loc.Text("Hello!") : Loc.Format("Hi, I'm {0}.", persona.Name));
    }

    private async Task FlyOffAsync(MascotActor bot)
    {
        bot.SayNow(null);
        bot.Goal = null;
        bot.PointTarget = null;
        bot.LookAt = null;
        bot.Clear();
        await bot.FlyTo(new Vector2((float)_layer.Bounds.Width + 160, bot.Position.Y - 120));
        _layer.Remove(bot);
    }

    private void OnFrame(float dt)
    {
        _time += dt;
        if (_bot is not { } bot) return;
        if (bot.ConversationLookAt != null) { SetTarget(null); return; }
        // A tour (or anything else queued) has the bot: stand aside.
        if (bot.Busy || bot.Held) { SetTarget(null); return; }
        if (_time - _personaCheckedAt > 0.5f)
        {
            _personaCheckedAt = _time;
            Dress();
            bot = _bot!;
        }
        var width = (float)_layer.Bounds.Width;
        var height = (float)_layer.Bounds.Height;
        if (Quiet && width >= 100)
        {
            // In its corner, keeping an eye on the pointer (or the AI's, while it works), saying nothing.
            SetTarget(null);
            bot.Goal = Corner(bot, width, height);
            bot.PointTarget = null;
            bot.LookAt = _ai is { Active: true, Pointer: { } ai } ? ai : _pointerIn ? _pointer : null;
            bot.SayNow(null);
            return;
        }
        // The AI is working the mouse and keyboard: the bot goes with its pointer and acts it out.
        if (_ai != null && width >= 100 && _ai.Drive(bot))
        {
            SetTarget(null);
            bot.SayNow(null);
            return;
        }
        if (!Remarking) _remarkSpot = null;
        if (Remarking)
        {
            // Saying its piece in the observer's bubble: it holds still where it is (wherever the pointer goes), so
            // the bubble's buttons stay put while the person reaches for them.
            SetTarget(null);
            _remarkSpot ??= bot.Position;
            bot.Goal = _remarkSpot;
            bot.PointTarget = null;
            bot.Pondering = false;
            bot.LookAt = _pointerIn ? _pointer : null;
            bot.SayNow(null);
            return;
        }
        // The pointer is on its speech bubble (reading it, or reaching past it): it holds still and keeps saying the
        // same thing, so the bubble doesn't slide away under the pointer.
        if (_pointerIn && bot.BubbleBounds is { } said && said.Inflate(16).Contains(new Point(_pointer.X, _pointer.Y)))
        {
            if (_readingSpot == null) Trace.WriteLine($"MascotCompanion.OnFrame: the pointer is on {bot.Name}'s bubble; holding still");
            _readingSpot ??= bot.Position;
            bot.Goal = _readingSpot;
            return;
        }
        _readingSpot = null;
        if (!_pointerIn || width < 100)
        {
            // Off in the corner until the pointer comes back.
            SetTarget(null);
            bot.Goal = Corner(bot, width, height);
            bot.PointTarget = null;
            bot.LookAt = null;
            bot.SayNow(null);
            return;
        }
        // Resting: a polite distance from the pointer, up and to the side with more room (with some give, so it
        // doesn't swap sides back and forth), and lazy: it only moves on once the pointer has moved well away.
        if (_pointer.X > width * 0.62f) _side = -1;
        else if (_pointer.X < width * 0.38f) _side = 1;
        var rest = Keep(_pointer + new Vector2(_side * bot.Height * RestDistance, -bot.Height * 0.35f), bot, width, height);
        if (_restGoal is not { } current || Vector2.Distance(current, rest) > bot.Height * 0.6f) _restGoal = rest;
        if (Thinking)
        {
            // Thinking about what it saw: resting by the pointer, hand to chin, "Hmm…", no remarks on controls.
            SetTarget(null);
            bot.Goal = _restGoal;
            bot.PointTarget = null;
            bot.Pondering = true;
            bot.LookAt = bot.Position + new Vector2(-bot.Height * 0.6f, -bot.Height * 2f);
            bot.SayNow(Loc.Format("Hmm{0}", new string('.', 1 + (int)(_time * 2.5f) % 3)));
            return;
        }
        bot.Pondering = false;
        var previous = _target;
        SetTarget(FindTarget());
        Rect? bounds = _target != null ? _layer.BoundsOf(_target) : null;
        // Something new to talk about: dart in beside it (on its far side from the pointer) for a moment, then back off.
        if (_target != null && !ReferenceEquals(_target, previous)) _dartUntil = _time + DartSeconds;
        if (_target != null && bounds is { } b && _time < _dartUntil)
        {
            var centre = new Vector2((float)b.Center.X, (float)b.Center.Y);
            var away = MathF.Sign(centre.X - _pointer.X) is var s && s != 0 ? s : _side;
            var spot = new Vector2(away > 0 ? (float)b.Right + bot.Height * 0.55f : (float)b.Left - bot.Height * 0.55f, centre.Y - bot.Height * 0.1f);
            // Never onto the pointer itself: if the spot lands near it, keep to the resting place.
            bot.Goal = Vector2.Distance(spot, _pointer) < bot.Height * 0.8f ? _restGoal : Keep(spot, bot, width, height);
        }
        else
        {
            bot.Goal = _restGoal;
        }
        bot.PointTarget = _target != null && bounds is { } target ? PointFor(target, bot) : null;
        // When it isn't pointing something out, it faces the pointer.
        bot.LookAt = _pointer;
    }

    /// <summary>Something the bot mustn't rest on (the Guide Me button), in the layer's coordinates; null for nothing.</summary>
    public Func<Rect?>? KeepClearOf { get; set; }

    /// <summary>Its corner, bottom right, or just left of anything there it must keep clear of (the Guide Me button).</summary>
    private Vector2 Corner(MascotActor bot, float width, float height)
    {
        var corner = new Vector2(width - bot.Scale * 1.2f, height - bot.Scale * MascotActor.CentreHeight - 12);
        if (KeepClearOf?.Invoke() is not { } clear) return corner;
        // The bot's own box at the corner: if it overlaps, it rests beside the thing, on its left.
        var box = new Rect(corner.X - bot.Scale * 0.8f, corner.Y - bot.Scale * 1.5f, bot.Scale * 1.6f, bot.Scale * (1.5f + MascotActor.CentreHeight));
        if (!box.Intersects(clear.Inflate(8))) return corner;
        return new Vector2((float)clear.Left - bot.Scale * 1.0f - 10, corner.Y);
    }

    /// <summary>How far (in its own heights) the bot rests from the pointer.</summary>
    public const float RestDistance = 1.5f;

    /// <summary>How long it stays darted in beside a newly found control before backing off.</summary>
    public const float DartSeconds = 2.2f;

    private Vector2? _restGoal;
    private float _dartUntil = -1;

    /// <summary>A spot kept wholly on the layer for the bot.</summary>
    private static Vector2 Keep(Vector2 spot, MascotActor bot, float width, float height)
    {
        var margin = bot.Scale * 0.8f;
        return new Vector2(
            Math.Clamp(spot.X, margin, Math.Max(margin, width - margin)),
            Math.Clamp(spot.Y, bot.Scale * 1.6f, Math.Max(bot.Scale * 1.6f, height - bot.Scale * MascotActor.CentreHeight)));
    }

    /// <summary>Where to point at a control: its middle if small or if the bot is over it, else its nearest part.</summary>
    private static Vector2 PointFor(Rect r, MascotActor bot)
    {
        var centre = new Vector2((float)r.Center.X, (float)r.Center.Y);
        if (r.Width < 260 && r.Height < 160) return centre;
        var near = new Vector2(Within(bot.Position.X, (float)r.Left + 20, (float)r.Right - 20), Within(bot.Position.Y, (float)r.Top + 20, (float)r.Bottom - 20));
        return Vector2.Distance(near, bot.Position) < bot.Height * 0.6f ? centre : near;
    }

    /// <summary>
    /// <paramref name="value"/> kept between <paramref name="low"/> and <paramref name="high"/>, or their middle when the
    /// range is empty: a wide but short control (a slim text box) has no room 20 pixels in from both its top and its
    /// bottom, and Math.Clamp throws for that (16 Nov 2026, it took the app down).
    /// </summary>
    internal static float Within(float value, float low, float high) => low > high ? (low + high) / 2 : Math.Clamp(value, low, high);

    private void SetTarget(Control? control)
    {
        if (ReferenceEquals(control, _target)) return;
        _target = control;
        var tip = control == null ? null : ToolTip.GetTip(control) as string;
        Trace.WriteLine($"MascotCompanion.SetTarget: {(tip == null ? "nothing" : $"\"{tip}\"")}");
        _bot?.SayNow(tip);
    }

    /// <summary>The control with a tooltip under the pointer, else the nearest one within <see cref="Reach"/>; the current one is kept a little longer.</summary>
    private Control? FindTarget()
    {
        if (_top == null) return null;
        if (_time - _scannedAt > 0.5f)
        {
            _scannedAt = _time;
            _tipped.Clear();
            foreach (var visual in _root.GetVisualDescendants())
                if (visual is Control { IsEffectivelyVisible: true } c && ToolTip.GetTip(c) is string { Length: > 0 }) _tipped.Add(c);
        }
        // Directly over one: the innermost control with a tip, from what the pointer is on.
        var at = _layer.TranslatePoint(new Point(_pointer.X, _pointer.Y), _top);
        if (at is { } point && _top.InputHitTest(point) is Visual hit)
        {
            for (Visual? v = hit; v != null; v = v.GetVisualParent())
                if (v is Control c && ToolTip.GetTip(c) is string { Length: > 0 }) return c;
        }
        if (_target != null && _layer.BoundsOf(_target) is { } current && Distance(current, _pointer) < Reach + 40) return _target;
        Control? best = null;
        var bestDistance = Reach;
        foreach (var c in _tipped)
        {
            if (_layer.BoundsOf(c) is not { } r || r.Width < 2) continue;
            var d = Distance(r, _pointer);
            if (d < bestDistance) { best = c; bestDistance = d; }
        }
        return best;
    }

    private static float Distance(Rect r, Vector2 p)
    {
        var dx = Math.Max(Math.Max((float)r.Left - p.X, 0), p.X - (float)r.Right);
        var dy = Math.Max(Math.Max((float)r.Top - p.Y, 0), p.Y - (float)r.Bottom);
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}
