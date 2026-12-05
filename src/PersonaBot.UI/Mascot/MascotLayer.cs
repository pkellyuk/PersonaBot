using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Rendering;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace PersonaBot.Mascot;

/// <summary>
/// A transparent layer over the whole window where the mascots fly. Each frame it moves every <see cref="MascotActor"/>
/// on, renders its 3D model into a Skia picture (on the UI thread, where the model's state lives) and hands the
/// pictures to the render thread to draw; speech bubbles in the website's style and tap ripples are drawn on top.
/// Clicks pass through to the app everywhere except on a bot: a bot can be poked (click) or picked up and thrown (drag).
/// </summary>
public sealed class MascotLayer : Control, ICustomHitTest
{
    private readonly List<MascotActor> _actors = [];
    private readonly Renderer3D _renderer = new();
    private readonly List<(Vector2 Point, long Ticks)> _dragTrail = [];
    private bool _frameRequested;
    private TimeSpan? _lastFrame;
    private MascotActor? _held;
    private Vector2 _grabOffset;
    private Vector2 _pressPoint;
    private bool _dragged;
    private int _frames;
    private long _renderTicks;

    // The website's speech bubble (brand-src/make_brand.py, bubble()): a dark navy fill falling from #18213F to
    // #0B1020, outlined in the wordmark's teal-blue-violet run, with light text.
    private static readonly Color BubbleTop = Color.Parse("#18213F");
    private static readonly Color BubbleBottom = Color.Parse("#0B1020");
    private static readonly Color[] BubbleEdge = [Color.Parse("#2DD4BF"), Color.Parse("#4F8CFF"), Color.Parse("#A78BFA")];
    private static readonly IBrush BubbleText = new ImmutableSolidColorBrush(Color.Parse("#F3F7FF"));
    private static readonly IBrush Unrevealed = new ImmutableSolidColorBrush(Colors.Transparent);
    private const double BubbleMaxWidth = 260;
    private const double BubbleFontSize = 14;

    /// <summary>Things it says when poked.</summary>
    private static readonly string[] PokeLines =
    [
        Loc.Mark("Hey!"), Loc.Mark("That tickles."), Loc.Mark("Careful, I'm carrying a calculator."), Loc.Mark("Boop."), Loc.Mark("Need a hand?"), Loc.Mark("Wheee!"),
        Loc.Mark("I'm on the clock, you know."), Loc.Mark("Press F1 and I'll show you around.")
    ];

    public MascotLayer()
    {
        Trace.WriteLine("MascotLayer: created");
        ClipToBounds = false;
        Focusable = false;
    }

    public IReadOnlyList<MascotActor> Actors => _actors;

    /// <summary>Quiet (Bot control): a poked bot spins happily but says nothing.</summary>
    public bool Quiet { get; set; }

    /// <summary>Each animation frame, before the bots move, with the seconds since the last.</summary>
    public event Action<float>? Frame;
    public event Action<MascotActor>? ActorTapped;

    /// <summary>Puts a bot on the layer at <paramref name="at"/> and starts the animation.</summary>
    public MascotActor Add(string name, MascotModel model, Vector2 at, float height = 110)
    {
        if (Broken) Trace.TraceWarning($"MascotLayer.Add: {name} added after the bots were taken away; it won't be shown");
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(model);
        Trace.WriteLine($"MascotLayer.Add: {name} at {at}, {height} px tall ({_actors.Count} already here)");
        var actor = new MascotActor(name, model, at, height);
        _actors.Add(actor);
        RequestFrame();
        return actor;
    }

    /// <summary>Takes a bot off the layer.</summary>
    public void Remove(MascotActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        Trace.WriteLine($"MascotLayer.Remove: {actor.Name}");
        actor.Clear();
        _actors.Remove(actor);
        if (_held == actor) _held = null;
        InvalidateVisual();
    }

    /// <summary>The middle of <paramref name="visual"/> in this layer's coordinates, or null when it isn't showing.</summary>
    public Vector2? CentreOf(Visual visual)
    {
        ArgumentNullException.ThrowIfNull(visual);
        if (!visual.IsEffectivelyVisible) return null;
        var point = visual.TranslatePoint(new Point(visual.Bounds.Width / 2, visual.Bounds.Height / 2), this);
        return point is { } p ? new Vector2((float)p.X, (float)p.Y) : null;
    }

    /// <summary><paramref name="visual"/>'s bounds in this layer's coordinates, or null when it isn't showing.</summary>
    public Rect? BoundsOf(Visual visual)
    {
        ArgumentNullException.ThrowIfNull(visual);
        if (!visual.IsEffectivelyVisible) return null;
        var topLeft = visual.TranslatePoint(default, this);
        return topLeft is { } p ? new Rect(p, visual.Bounds.Size) : null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Trace.WriteLine($"MascotLayer: attached, {_actors.Count} bot(s)");
        _lastFrame = null;
        if (_actors.Count > 0) RequestFrame();
    }

    private void RequestFrame()
    {
        if (Broken) return;
        if (_frameRequested) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        _frameRequested = true;
        top.RequestAnimationFrame(OnFrame);
    }

    /// <summary>One animation frame: move everyone on, keep idle ones on screen, redraw.</summary>
    private void OnFrame(TimeSpan now)
    {
        _frameRequested = false;
        var dt = _lastFrame is { } last ? (float)(now - last).TotalSeconds : 1 / 60f;
        _lastFrame = now;
        if (_actors.Count == 0)
        {
            Trace.WriteLine("MascotLayer.OnFrame: no bots left; the animation stops");
            _lastFrame = null;
            InvalidateVisual();
            return;
        }
        var area = new Vector2((float)Bounds.Width, (float)Bounds.Height);
        try
        {
            // Whoever steers the bots (the companion) goes first, so they move this frame.
            Frame?.Invoke(Math.Clamp(dt, 0, 0.05f));
            foreach (var actor in _actors.ToArray())
            {
                actor.Area = area;
                actor.Update(dt);
                if (actor.Loose) KeepOnScreen(actor);
            }
            _failures = 0;
        }
        catch (Exception ex)
        {
            if (Fail("OnFrame", ex)) return;
        }
        InvalidateVisual();
        RequestFrame();
    }

    /// <summary>Errors in a row; at <see cref="FailureLimit"/> the bots are taken away rather than the app.</summary>
    private int _failures;

    public const int FailureLimit = 5;

    /// <summary>True once the bots were taken away after repeated errors (until the app starts again).</summary>
    public bool Broken { get; private set; }

    /// <summary>
    /// The bots are decoration: an error in them (16 Nov 2026: an exception in the companion's sums took the whole app
    /// down) is logged and the frame skipped, and if it keeps happening the bots leave and the animation stops.
    /// Returns true when the bots have been taken away.
    /// </summary>
    private bool Fail(string where, Exception ex)
    {
        _failures++;
        Trace.TraceError($"MascotLayer.{where}: error {_failures} of {FailureLimit} in a row: {ex}");
        if (_failures < FailureLimit) return false;
        Broken = true;
        Trace.TraceError("MascotLayer: the bots keep failing; taking them away for the rest of this run");
        foreach (var actor in _actors.ToArray())
        {
            try { actor.Clear(); } catch (Exception clearing) { Trace.TraceWarning($"MascotLayer.Fail: clearing {actor.Name}: {clearing.Message}"); }
        }
        _actors.Clear();
        Frame = null;
        InvalidateVisual();
        return true;
    }

    /// <summary>Stops a bot that has nothing to do (or was thrown) from drifting off the edges.</summary>
    private void KeepOnScreen(MascotActor actor)
    {
        var width = (float)Bounds.Width;
        var height = (float)Bounds.Height;
        if (width < 1 || height < 1) return;
        var halfWidth = actor.Scale * 0.7f;
        var top = actor.Scale * 1.45f;
        var bottom = actor.Scale * MascotActor.CentreHeight;
        var p = actor.Position;
        var v = actor.Velocity;
        if (p.X < halfWidth) { p.X = halfWidth; v.X = MathF.Abs(v.X) * 0.4f; }
        if (p.X > width - halfWidth) { p.X = width - halfWidth; v.X = -MathF.Abs(v.X) * 0.4f; }
        if (p.Y < top) { p.Y = top; v.Y = MathF.Abs(v.Y) * 0.4f; }
        if (p.Y > height - bottom) { p.Y = height - bottom; v.Y = -MathF.Abs(v.Y) * 0.4f; }
        if (p == actor.Position) return;
        actor.Position = p;
        actor.Velocity = v;
    }

    /// <summary>The square sprite a bot is drawn in: the camera shows this many model units from top to bottom.</summary>
    private float SpriteUnits()
    {
        var distance = Vector3.Distance(_renderer.CameraPosition, _renderer.CameraTarget);
        return 2 * distance * MathF.Tan(_renderer.FieldOfViewDegrees * MathF.PI / 360);
    }

    public override void Render(DrawingContext context)
    {
        if (_actors.Count == 0 || Broken) return;
        try
        {
            RenderBots(context);
        }
        catch (Exception ex)
        {
            Fail("Render", ex);
        }
    }

    private void RenderBots(DrawingContext context)
    {
        var started = Stopwatch.GetTimestamp();
        var sprites = new List<Sprite>(_actors.Count);
        var units = SpriteUnits();
        foreach (var actor in _actors)
        {
            var size = (int)MathF.Ceiling(actor.Scale * units);
            if (size < 8) continue;
            using var recorder = new SKPictureRecorder();
            var canvas = recorder.BeginRecording(new SKRect(0, 0, size, size));
            _renderer.Render(canvas, size, size, actor.Model.Root, actor.World);
            var centre = actor.Position + new Vector2(0, actor.Bob);
            sprites.Add(new Sprite(recorder.EndRecording(), centre.X - size / 2f, centre.Y - size / 2f));
        }
        context.Custom(new SpriteDraw(new Rect(Bounds.Size), sprites));
        foreach (var actor in _actors)
        {
            DrawTap(context, actor);
            DrawBubble(context, actor);
            DrawTag(context, actor);
        }
        _renderTicks += Stopwatch.GetTimestamp() - started;
        if (++_frames % 600 == 0)
        {
            Trace.WriteLine($"MascotLayer.Render: {_frames} frames, {_actors.Count} bot(s), average {Stopwatch.GetElapsedTime(0, _renderTicks).TotalMilliseconds / 600:0.00} ms to prepare a frame");
            _renderTicks = 0;
        }
    }

    /// <summary>A ripple where the bot last tapped, for half a second.</summary>
    private static void DrawTap(DrawingContext context, MascotActor actor)
    {
        if (actor.LastTap is not { } tap) return;
        var age = actor.Time - tap.Time;
        if (age is < 0 or > 0.6f) return;
        var fade = 1 - age / 0.6f;
        for (var ring = 0; ring < 2; ring++)
        {
            var radius = 5 + (age - ring * 0.12f) * 55;
            if (radius < 5) continue;
            var pen = new Pen(new SolidColorBrush(BubbleEdge[ring], fade), 2.5 - ring);
            context.DrawEllipse(null, pen, new Point(tap.At.X, tap.At.Y), radius, radius);
        }
    }

    /// <summary>
    /// The bot's words in a bubble above its head (or below its feet near the top), typed out as it talks, with a tail
    /// to the bot. The whole text is laid out from the start so the bubble doesn't grow as the words appear.
    /// </summary>
    /// <summary>
    /// The little tag over a working bot's head ("&lt;/&gt;", "$_"): a small rounded label that pops up, drifts up a
    /// touch and fades, beside any speech bubble rather than on it.
    /// </summary>
    private void DrawTag(DrawingContext context, MascotActor actor)
    {
        if (actor.Tag is not { Length: > 0 } tag) return;
        var age = actor.Time - actor.TagStarted;
        var opacity = Math.Clamp(Math.Min(age * 6, (1.4 - age) * 3), 0, 1);
        if (opacity <= 0) return;
        var text = new FormattedText(tag, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Consolas, Cascadia Mono, monospace"), FontStyle.Normal, FontWeight.Bold), 13,
            new SolidColorBrush(Color.Parse("#0E1A2A"), opacity));
        var centre = actor.Position + new Vector2(0, actor.Bob);
        var width = text.WidthIncludingTrailingWhitespace + 14;
        var height = text.Height + 6;
        // Up and to the side of its head, rising a little as it shows.
        var x = centre.X + actor.Scale * 0.9f;
        var y = centre.Y - actor.Scale * 1.6f - height - age * 10;
        var box = new Rect(Math.Clamp(x, 4, Math.Max(4, Bounds.Width - width - 4)), Math.Max(4, y), width, height);
        context.DrawRectangle(new SolidColorBrush(Color.Parse("#76DCC6"), opacity), null, box, height / 2, height / 2);
        context.DrawText(text, new Point(box.Left + 7, box.Top + 3));
    }

    private void DrawBubble(DrawingContext context, MascotActor actor)
    {
        if (actor.Speech is not { Length: > 0 } words)
        {
            actor.BubbleBounds = null;
            return;
        }
        var text = new FormattedText(words, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold), BubbleFontSize, BubbleText)
        { MaxTextWidth = BubbleMaxWidth, TextAlignment = TextAlignment.Left };
        var shown = Math.Clamp((int)((actor.Time - actor.SpeechStarted) * 45), 0, words.Length);
        if (shown < words.Length) text.SetForegroundBrush(Unrevealed, shown, words.Length - shown);
        var padX = 14.0;
        var padY = 9.0;
        var width = text.WidthIncludingTrailingWhitespace + padX * 2;
        var height = text.Height + padY * 2;
        var centre = actor.Position + new Vector2(0, actor.Bob);
        var headTop = centre.Y - actor.Scale * 1.5f;
        var feet = centre.Y + actor.Scale * MascotActor.CentreHeight;
        var above = headTop - height - 14 >= 4;
        var y = above ? headTop - height - 14 : feet + 14;
        var x = Math.Clamp(centre.X - width * 0.3, 4, Math.Max(4, Bounds.Width - width - 4));
        var box = new Rect(x, y, width, height);
        // Where it is, so the companion can hold still while the pointer is on it.
        actor.BubbleBounds = box;
        var radius = Math.Min(16, height / 2);
        // The tail leaves the bubble's edge nearest the bot and points at its head (or feet).
        // (A very short bubble has no room between its rounded ends: then the tail leaves from its middle.)
        var baseX = box.Left + radius + 8 > box.Right - radius - 8 ? box.Center.X : Math.Clamp(centre.X, box.Left + radius + 8, box.Right - radius - 8);
        var edgeY = above ? box.Bottom : box.Top;
        var tip = new Point(Math.Clamp(centre.X, box.Left, box.Right) + (centre.X < baseX ? -4 : 4), above ? headTop - 2 : feet + 2);
        var inward = above ? -2 : 2;
        var fill = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, box.Top, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(0, box.Bottom, RelativeUnit.Absolute),
            GradientStops = { new GradientStop(BubbleTop, 0), new GradientStop(BubbleBottom, 1) }
        };
        var edge = new Pen(new LinearGradientBrush
        {
            StartPoint = new RelativePoint(box.Left, 0, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(box.Right, 0, RelativeUnit.Absolute),
            GradientStops = { new GradientStop(BubbleEdge[0], 0), new GradientStop(BubbleEdge[1], 0.5), new GradientStop(BubbleEdge[2], 1) }
        }, 2, lineJoin: PenLineJoin.Round);
        // A soft shadow so the bubble reads over busy screens.
        context.DrawRectangle(new SolidColorBrush(Colors.Black, 0.35), null, box.Translate(new Avalonia.Vector(0, 3)).Inflate(1), radius, radius);
        context.DrawRectangle(fill, edge, box, radius, radius);
        var tail = new StreamGeometry();
        using (var g = tail.Open())
        {
            g.BeginFigure(new Point(baseX - 9, edgeY + inward), true);
            g.LineTo(tip);
            g.LineTo(new Point(baseX + 9, edgeY + inward));
            g.EndFigure(true);
        }
        context.DrawGeometry(above ? new SolidColorBrush(BubbleBottom) : new SolidColorBrush(BubbleTop), null, tail);
        context.DrawLine(edge, new Point(baseX - 9, edgeY), tip);
        context.DrawLine(edge, new Point(baseX + 9, edgeY), tip);
        context.DrawText(text, new Point(box.Left + padX, box.Top + padY));
    }

    /// <summary>Hits only the bots, so everything else goes through to the app beneath.</summary>
    public bool HitTest(Point point) => ActorAt(new Vector2((float)point.X, (float)point.Y)) != null;

    private MascotActor? ActorAt(Vector2 point)
    {
        for (var i = _actors.Count - 1; i >= 0; i--)
        {
            var actor = _actors[i];
            var centre = actor.Position + new Vector2(0, actor.Bob);
            var d = point - centre;
            if (MathF.Abs(d.X) <= actor.Scale * 0.75f && d.Y >= -actor.Scale * 1.45f && d.Y <= actor.Scale * MascotActor.CentreHeight) return actor;
        }
        return null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var p = e.GetPosition(this);
        var point = new Vector2((float)p.X, (float)p.Y);
        if (ActorAt(point) is not { } actor) return;
        Trace.WriteLine($"MascotLayer.OnPointerPressed: {actor.Name} picked up at {point}");
        _held = actor;
        _grabOffset = actor.Position - point;
        _pressPoint = point;
        _dragged = false;
        _dragTrail.Clear();
        _dragTrail.Add((point, Stopwatch.GetTimestamp()));
        actor.Grab();
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_held is not { } actor) return;
        var p = e.GetPosition(this);
        var point = new Vector2((float)p.X, (float)p.Y);
        if (!_dragged && Vector2.Distance(point, _pressPoint) > 4)
        {
            _dragged = true;
            Trace.WriteLine($"MascotLayer.OnPointerMoved: dragging {actor.Name}");
        }
        actor.Carry(point + _grabOffset);
        _dragTrail.Add((point, Stopwatch.GetTimestamp()));
        if (_dragTrail.Count > 12) _dragTrail.RemoveAt(0);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_held is not { } actor) return;
        _held = null;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (!_dragged)
        {
            actor.Release(Vector2.Zero);
            var line = Loc.Text(PokeLines[Random.Shared.Next(PokeLines.Length)]);
            Trace.WriteLine($"MascotLayer.OnPointerReleased: {actor.Name} poked");
            actor.Poke(Quiet ? null : line);
            ActorTapped?.Invoke(actor);
            return;
        }
        // Thrown at the speed the pointer was moving over its last tenth of a second.
        var now = Stopwatch.GetTimestamp();
        var recent = _dragTrail.Where(s => Stopwatch.GetElapsedTime(s.Ticks, now).TotalSeconds < 0.1).ToList();
        var velocity = Vector2.Zero;
        if (recent.Count >= 2)
        {
            var seconds = (float)Stopwatch.GetElapsedTime(recent[0].Ticks, recent[^1].Ticks).TotalSeconds;
            if (seconds > 0.005f) velocity = (recent[^1].Point - recent[0].Point) / seconds;
        }
        Trace.WriteLine($"MascotLayer.OnPointerReleased: {actor.Name} dropped at {actor.Position}, thrown at {velocity}");
        actor.Release(velocity);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_held is not { } actor) return;
        Trace.WriteLine($"MascotLayer.OnPointerCaptureLost: {actor.Name} let go");
        _held = null;
        actor.Release(Vector2.Zero);
    }

    private sealed record Sprite(SKPicture Picture, float X, float Y);

    /// <summary>Draws the frame's recorded bots on the render thread. The pictures are immutable, so it's safe there.</summary>
    private sealed class SpriteDraw(Rect bounds, List<Sprite> sprites) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            var canvas = lease.SkCanvas;
            foreach (var sprite in sprites)
            {
                canvas.Save();
                canvas.Translate(sprite.X, sprite.Y);
                canvas.DrawPicture(sprite.Picture);
                canvas.Restore();
            }
        }

        public void Dispose()
        {
            foreach (var sprite in sprites) sprite.Picture.Dispose();
            sprites.Clear();
        }
    }
}
