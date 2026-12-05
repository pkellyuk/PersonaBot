using System.Diagnostics;
using System.Numerics;

namespace PersonaBot.Mascot;

/// <summary>
/// One mascot on screen: where it is, how it moves and what it's doing, in the overlay's units (device-independent
/// pixels, y down). It flies with a jetpack (steering, leaning and banking into its moves, flames sized by thrust),
/// hovers with a bob, and does things in order from a queue: fly somewhere, say something, point, tap, dance on an
/// edge, fall off one and catch itself. Each thing returns a task that completes when it's done. Pure logic: the
/// overlay (MascotLayer) draws it.
/// </summary>
public sealed partial class MascotActor
{
    /// <summary>Model units from the feet to the middle of the bot (the point <see cref="Position"/> names).</summary>
    public const float CentreHeight = 1.3f;

    /// <summary>The model's height in model units, antenna to feet.</summary>
    public const float ModelHeight = 2.7f;

    public MascotActor(string name, MascotModel model, Vector2 position, float height = 110)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(model);
        if (height < 20) throw new ArgumentOutOfRangeException(nameof(height));
        Name = name;
        Model = model;
        Position = position;
        Height = height;
        Trace.WriteLine($"MascotActor: {name} at {position}, {height} px tall");
    }

    public string Name { get; }
    public MascotModel Model { get; }

    /// <summary>The middle of the bot.</summary>
    public Vector2 Position { get; set; }
    public Vector2 Velocity { get; set; }

    /// <summary>The bot's height on screen.</summary>
    public float Height { get; set; }

    /// <summary>Pixels per model unit.</summary>
    public float Scale => Height / ModelHeight;

    /// <summary>The point under its feet.</summary>
    public Vector2 Feet => Position + new Vector2(0, CentreHeight * Scale);

    /// <summary>The words in its speech bubble, or null.</summary>
    public string? Speech { get; private set; }

    /// <summary>When (in <see cref="Time"/>) the current speech began: the bubble types it out from then.</summary>
    public float SpeechStarted { get; private set; }

    /// <summary>True while someone holds it with the mouse: its steps wait, and it dangles.</summary>
    public bool Held { get; private set; }

    /// <summary>
    /// Where the model sits for the renderer: turned, pitched and banked about its middle, and moved so its middle is
    /// on the camera's target (the middle of the sprite the overlay draws it in).
    /// </summary>
    public Matrix4x4 World =>
        Matrix4x4.CreateTranslation(0, -CentreHeight, 0)
        * Matrix4x4.CreateRotationX(Pitch)
        * Matrix4x4.CreateRotationY(Yaw)
        * Matrix4x4.CreateRotationZ(Bank)
        * Matrix4x4.CreateTranslation(0, SpriteCentreHeight, 0);

    /// <summary>The model height the renderer's camera looks at (Renderer3D.CameraTarget's y).</summary>
    public const float SpriteCentreHeight = 1.2f;

    /// <summary>Picked up by the mouse.</summary>
    public void Grab()
    {
        Trace.WriteLine($"MascotActor.Grab: {Name} at {Position}");
        Held = true;
        Velocity = Vector2.Zero;
        Face(MascotFace.Surprised, 0);
    }

    /// <summary>Carried to <paramref name="point"/> while held.</summary>
    public void Carry(Vector2 point)
    {
        if (!Held) return;
        Position = point;
    }

    /// <summary>Let go, moving at <paramref name="velocity"/>: it tumbles, then its jetpack catches it.</summary>
    public void Release(Vector2 velocity)
    {
        Trace.WriteLine($"MascotActor.Release: {Name} at {Position}, thrown at {velocity}");
        if (!Held) return;
        Held = false;
        Loose = true;
        var speed = velocity.Length();
        Velocity = speed > MaxSpeed * 2 ? velocity / speed * MaxSpeed * 2 : velocity;
        Face(speed > 300 ? MascotFace.Squeeze : MascotFace.Happy, 1);
        _thrown = speed > 300 ? 0.6f : 0;
        if (_thrown > 0) return;
        MascotModel.PointArm(Model.ArmLeft, Vector3.Zero);
        MascotModel.PointArm(Model.ArmRight, Vector3.Zero);
    }

    private float _thrown;

    /// <summary>True while it tumbles after being thrown.</summary>
    public bool Tumbling => _thrown > 0;

    /// <summary>True from being dropped until it starts its next step: the layer keeps it on screen meanwhile.</summary>
    public bool Loose { get; private set; }

    /// <summary>Where a tap last landed, and when (for the ripple the overlay draws).</summary>
    public (Vector2 At, float Time)? LastTap { get; private set; }

    /// <summary>Turning to face its way (radians about the vertical; 0 faces the viewer).</summary>
    public float Yaw { get; private set; } = 0.3f;
    public float Pitch { get; private set; }
    public float Bank { get; private set; }

    /// <summary>The bob added to its drawn position while hovering.</summary>
    public float Bob { get; private set; }
    public float Time { get; private set; }
    public float Thrust { get; private set; } = 1;

    /// <summary>True while it stands on something (flames off).</summary>
    public bool Standing { get; private set; }

    /// <summary>Whether anything is queued or under way.</summary>
    public bool Busy => _current != null || _queue.Count > 0;

    public const float MaxSpeed = 650;
    public const float MaxAcceleration = 1800;
    public const float Gravity = 2200;

    private readonly Queue<Step> _queue = new();
    private Step? _current;
    private float _faceTimer;
    private float _yawTarget = 0.3f;
    private Vector2 _lastVelocity;

    /// <summary>A queued thing to do: updated each frame until it says it's done.</summary>
    private abstract class Step
    {
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public float Elapsed;
        public abstract string Describe();
        /// <summary>Moves the actor on by <paramref name="dt"/> seconds; true when finished.</summary>
        public abstract bool Update(MascotActor actor, float dt);
        public virtual void Begin(MascotActor actor) { }
        public virtual void End(MascotActor actor) { }
    }

    private Task Enqueue(Step step)
    {
        Trace.WriteLine($"MascotActor.Enqueue: {Name}: {step.Describe()} ({_queue.Count} waiting)");
        _queue.Enqueue(step);
        return step.Done.Task;
    }

    /// <summary>Stops whatever it's doing and drops the queue; their tasks complete.</summary>
    public void Clear()
    {
        Trace.WriteLine($"MascotActor.Clear: {Name}: dropping {(_current != null ? 1 : 0) + _queue.Count} step(s)");
        _current?.End(this);
        _current?.Done.TrySetResult();
        _current = null;
        while (_queue.TryDequeue(out var step)) step.Done.TrySetResult();
        Speech = null;
        Model.SetFace(MascotFace.Open);
    }

    public Task FlyTo(Vector2 point) => Enqueue(new FlyStep(point));
    public Task Hover(float seconds) => Enqueue(new WaitStep(seconds, MascotFace.Open));
    public Task Say(string words, float? seconds = null) => Enqueue(new SayStep(words, seconds ?? Math.Clamp(1.5f + words.Length * 0.055f, 2, 9)));
    /// <summary>Flies beside <paramref name="point"/> and points at it for <paramref name="seconds"/>, saying <paramref name="words"/> if given.</summary>
    public Task PointAt(Vector2 point, float seconds = 2, string? words = null) =>
        Enqueue(new PointStep(point, words == null ? seconds : MathF.Max(seconds, 1.5f + words.Length * 0.055f), words));
    public Task Tap(Vector2 point) => Enqueue(new TapStep(point));
    /// <summary>Lands with its feet on <paramref name="feet"/> (the top edge of something) and dances there.</summary>
    public Task DanceOn(Vector2 feet, float seconds = 4) => Enqueue(new DanceStep(feet, seconds));
    /// <summary>Stands on an edge at <paramref name="feet"/>, walks off its end at <paramref name="edgeX"/>, falls and catches itself.</summary>
    public Task FallOff(Vector2 feet, float edgeX) => Enqueue(new FallStep(feet, edgeX));
    public Task Celebrate() => Enqueue(new CelebrateStep());

    /// <summary>Moves everything on by <paramref name="dt"/> seconds (a frame).</summary>
    public void Update(float dt)
    {
        dt = Math.Clamp(dt, 0, 0.05f);
        Time += dt;
        if (Held)
        {
            // Dangling from the pointer: legs kicking, flames sputtering, steps waiting.
            Standing = false;
            Velocity = Vector2.Zero;
            Model.HipLeft.Rotation = new Vector3(MathF.Sin(Time * 12) * 0.5f, 0, 0.1f);
            Model.HipRight.Rotation = new Vector3(-MathF.Sin(Time * 12) * 0.5f, 0, -0.1f);
            MascotModel.PointArm(Model.ArmLeft, new Vector3(-0.8f, 0.9f + MathF.Sin(Time * 10) * 0.3f, 0.2f));
            MascotModel.PointArm(Model.ArmRight, new Vector3(0.8f, 0.9f - MathF.Sin(Time * 10) * 0.3f, 0.2f));
            Bank = MathF.Sin(Time * 5) * 0.2f;
            Model.SetThrust(0.3f + 0.3f * MathF.Abs(MathF.Sin(Time * 9)), Time);
            return;
        }
        if (_thrown > 0)
        {
            // Thrown: tumbling through the air until the jetpack catches it.
            _thrown -= dt;
            Velocity = Velocity * MathF.Exp(-dt * 1.2f) + new Vector2(0, Gravity * 0.4f * dt);
            Position += Velocity * dt;
            Bank += dt * MathF.Sign(Velocity.X == 0 ? 1 : Velocity.X) * -9;
            Model.SetThrust(0, Time);
            if (_thrown <= 0)
            {
                Bank = MathF.IEEERemainder(Bank, MathF.PI * 2);
                MascotModel.PointArm(Model.ArmLeft, Vector3.Zero);
                MascotModel.PointArm(Model.ArmRight, Vector3.Zero);
            }
            return;
        }
        if (_current == null && _queue.TryDequeue(out var next))
        {
            _current = next;
            Loose = false;
            Trace.WriteLine($"MascotActor.Update: {Name} starts {next.Describe()}");
            next.Begin(this);
        }
        Standing = false;
        if (_current != null)
        {
            _current.Elapsed += dt;
            if (_current.Update(this, dt))
            {
                Trace.WriteLine($"MascotActor.Update: {Name} finished {_current.Describe()} after {_current.Elapsed:0.0}s");
                _current.End(this);
                _current.Done.TrySetResult();
                _current = null;
            }
        }
        else
        {
            // Free: hover where the companion wants it (or stay put), point at what it's pointing at, and talk.
            if (Goal is { } goal) Steer(goal, dt, MaxSpeed * 0.85f);
            else Hold(Position, dt);
            Aim(PointTarget);
            // Working off-screen (code, commands, reading): a random run of small moves (MascotActor.Work.cs).
            ActOutWork(dt);
            if (_typing > 0)
            {
                // Typing: both hands forward and down, tapping in turn.
                _typing -= dt;
                var tap = MathF.Sin(Time * 30) * 0.22f;
                MascotModel.PointArm(Model.ArmLeft, new Vector3(-0.28f, -0.3f + tap, 0.9f));
                MascotModel.PointArm(Model.ArmRight, new Vector3(0.28f, -0.3f - tap, 0.9f));
                _yawTarget = 0.1f;
            }
            if (Pondering)
            {
                // Thinking: hand to its chin, a slow sway.
                MascotModel.PointArm(Model.ArmRight, new Vector3(-0.45f, 0.75f, 0.5f));
                Model.Body.Rotation = new Vector3(0, 0, MathF.Sin(Time * 1.6f) * 0.06f);
            }
            if (Speech != null) Model.SetMouthOpen((Time - SpeechStarted) * 45 < Speech.Length && MathF.Sin(Time * 18) > 0);
        }
        // Speaking aloud: the mouth follows the voice's loudness, over any bubble-talk.
        if (VoiceLevel > 0.02f || _voiceMouth)
        {
            Model.SetMouthOpen(VoiceLevel > 0.14f);
            _voiceMouth = VoiceLevel > 0.02f;
        }
        Animate(dt);
    }

    private bool _voiceMouth;
    private float _typing;
    private bool _pondering;

    /// <summary>Thinking something over (Helpful mode's remarks): hand to chin, looking up, swaying a little.</summary>
    public bool Pondering
    {
        get => _pondering;
        set
        {
            if (_pondering == value) return;
            _pondering = value;
            if (!value) Model.Body.Rotation = Vector3.Zero;
        }
    }

    /// <summary>
    /// The AI clicked at <paramref name="at"/> (layer coordinates; null where it is pointing already): a quick jab
    /// towards it with the pointing hand, and a pleased face.
    /// </summary>
    public void Press(Vector2? at)
    {
        if (_current != null) return;
        var target = at ?? PointTarget;
        if (target is { } t && t != Position)
        {
            PointTarget = t;
            Velocity += Vector2.Normalize(t - Position) * 320;
        }
        Face(MascotFace.Happy, 0.5f);
    }

    /// <summary>The AI is typing: the bot taps away with both hands for <paramref name="seconds"/>.</summary>
    public void TypeFor(float seconds)
    {
        if (_current != null) return;
        _typing = Math.Max(_typing, Math.Clamp(seconds, 0.1f, 5f));
    }

    /// <summary>Where its speech bubble was last drawn (layer coordinates), or null when it isn't saying anything.</summary>
    public Avalonia.Rect? BubbleBounds { get; set; }

    /// <summary>How loud (0–1) this bot's voice is right now, while it speaks aloud; its mouth opens with it.</summary>
    public float VoiceLevel { get; set; }

    /// <summary>Where to hover when nothing is queued (the companion sets it each frame); null to stay put.</summary>
    public Vector2? Goal { get; set; }

    /// <summary>What to point at when nothing is queued; null to let the arms hang.</summary>
    public Vector2? PointTarget { get; set; }

    /// <summary>What to face when nothing is queued and it isn't pointing (the companion sets the pointer); null for none.</summary>
    public Vector2? LookAt { get; set; }

    /// <summary>Who this bot is facing during a conversation, including while it speaks.</summary>
    public Vector2? ConversationLookAt { get; set; }

    /// <summary>
    /// Says <paramref name="words"/> now, outside the queue (the companion's remarks), or clears the bubble with null.
    /// The same words again don't start the bubble over. Ignored while a queued step is running.
    /// </summary>
    public void SayNow(string? words)
    {
        if (_current != null || words == Speech) return;
        Trace.WriteLine($"MascotActor.SayNow: {Name}: {(words == null ? "quiet" : $"{words.Length} characters")}");
        Speech = string.IsNullOrWhiteSpace(words) ? null : words;
        SpeechStarted = Time;
        if (Speech == null) Model.SetMouthOpen(false);
        else Face(MascotFace.Happy, 0.6f);
    }

    /// <summary>Steers towards <paramref name="target"/>, slowing to arrive. Returns the distance left.</summary>
    private float Steer(Vector2 target, float dt, float speed = MaxSpeed)
    {
        var offset = target - Position;
        var distance = offset.Length();
        var desired = distance < 0.5f ? Vector2.Zero : offset / distance * MathF.Min(speed, distance * 4);
        var change = desired - Velocity;
        var limit = MaxAcceleration * dt;
        if (change.Length() > limit) change = Vector2.Normalize(change) * limit;
        Velocity += change;
        Position += Velocity * dt;
        return distance;
    }

    /// <summary>Hovers at <paramref name="spot"/>.</summary>
    private void Hold(Vector2 spot, float dt) => Steer(spot, dt, MaxSpeed * 0.4f);

    /// <summary>Lean, bank, turn, bob, flames, legs and arms from how it is moving.</summary>
    private void Animate(float dt)
    {
        var acceleration = dt > 0 ? (Velocity - _lastVelocity) / dt : Vector2.Zero;
        _lastVelocity = Velocity;
        var speed = Velocity.Length();
        // Facing: along a fast sideways flight, otherwise three-quarters to the viewer.
        // Free, it faces what it points at, else whoever it's with (the pointer), even while flying; with neither, or
        // on a queued move, it faces its way when flying fast, else three-quarters to the viewer.
        var neckPitch = 0f;
        if (ConversationLookAt is { } partner && _current is not FlyStep)
            _yawTarget = MathF.Sign(partner.X - Position.X) * 0.95f;
        else if (_current == null && PointTarget is { } target) _yawTarget = MathF.Sign(target.X - Position.X) * 0.55f;
        else if (_current == null && LookAt is { } look)
        {
            var toward = look - (Position + new Vector2(0, -Scale * 1.0f));
            _yawTarget = Math.Clamp(toward.X / (Height * 1.2f), -1, 1) * 0.9f;
            // Its head tips up or down towards it too.
            neckPitch = Math.Clamp(toward.Y / (Height * 2.5f), -0.35f, 0.35f);
        }
        else if (MathF.Abs(Velocity.X) > 80) _yawTarget = MathF.Sign(Velocity.X) * MathF.Min(1.1f, MathF.Abs(Velocity.X) / 400);
        else if (_current is not PointStep and not TapStep) _yawTarget = 0.45f;
        var neck = Model.Neck.Rotation;
        Model.Neck.Rotation = neck with { X = neck.X + (neckPitch - neck.X) * (1 - MathF.Exp(-dt * 6)) };
        Yaw += (_yawTarget - Yaw) * (1 - MathF.Exp(-dt * 7));
        // Lean into the move: bank against sideways motion, pitch forward with speed.
        var bank = Standing ? 0 : -Math.Clamp(Velocity.X / MaxSpeed, -1, 1) * 0.35f - Math.Clamp(acceleration.X / MaxAcceleration, -1, 1) * 0.12f;
        Bank += (bank - Bank) * (1 - MathF.Exp(-dt * 8));
        var pitch = Standing ? 0 : Math.Clamp(speed / MaxSpeed, 0, 1) * 0.25f;
        Pitch += (pitch - Pitch) * (1 - MathF.Exp(-dt * 6));
        Bob = Standing ? 0 : MathF.Sin(Time * 2.4f) * 0.04f * Height * Math.Clamp(1 - speed / 200, 0, 1);
        // Flames: off when standing; hovering is 1; climbing and accelerating burn harder.
        var thrust = Standing ? 0 : Math.Clamp(1 + (-acceleration.Y) / 1800 + speed / MaxSpeed * 0.4f, 0.6f, 2);
        Thrust += (thrust - Thrust) * (1 - MathF.Exp(-dt * 10));
        Model.SetThrust(Thrust, Time);
        // Legs trail when flying, swing a little while hovering.
        if (!Standing)
        {
            var trail = Math.Clamp(speed / MaxSpeed, 0, 1) * 0.6f;
            Model.HipLeft.Rotation = new Vector3(-0.25f - trail + MathF.Sin(Time * 3.1f) * 0.12f, 0, 0.06f);
            Model.HipRight.Rotation = new Vector3(-0.15f - trail + MathF.Sin(Time * 3.1f + 1.4f) * 0.12f, 0, -0.06f);
        }
        if (_faceTimer > 0)
        {
            _faceTimer -= dt;
            if (_faceTimer <= 0) Model.SetFace(MascotFace.Open);
        }
    }

    /// <summary>Shows a face for a while, then back to open eyes.</summary>
    private void Face(MascotFace face, float seconds)
    {
        Model.SetFace(face);
        _faceTimer = seconds;
    }

    /// <summary>The bot was clicked: a happy spin and a word.</summary>
    public void Poke(string? words = null)
    {
        Trace.WriteLine($"MascotActor.Poke: {Name}");
        Face(MascotFace.Happy, 1.2f);
        _yawTarget = Yaw + MathF.PI * 2;
        Velocity += new Vector2(0, -220);
        if (words != null && !Busy) _ = Say(words, 2.5f);
    }

    /// <summary>Where the right hand's shoulder is on screen.</summary>
    private Vector2 Shoulder(float side) => Position + new Vector2(side * 0.5f * Scale * MathF.Cos(Yaw), (CentreHeight - 1.0f) * Scale);

    /// <summary>Points the right arm at a point on screen (or lets both hang with null).</summary>
    private void Aim(Vector2? target)
    {
        if (target is not { } t)
        {
            MascotModel.PointArm(Model.ArmRight, Vector3.Zero);
            MascotModel.PointArm(Model.ArmLeft, Vector3.Zero);
            return;
        }
        var shoulder = Shoulder(1);
        var d = t - shoulder;
        // Screen to the bot's body: x right, y up, a little towards the viewer; undo its turn.
        var world = Vector3.Normalize(new Vector3(d.X, -d.Y, MathF.Max(20, d.Length() * 0.25f)));
        var body = Vector3.Transform(world, Matrix4x4.CreateRotationY(-Yaw));
        MascotModel.PointArm(Model.ArmRight, body);
    }

    private sealed class FlyStep(Vector2 target) : Step
    {
        public override string Describe() => $"fly to {target}";
        public override bool Update(MascotActor actor, float dt) => actor.Steer(target, dt) < 4 && actor.Velocity.Length() < 40;
    }

    private sealed class WaitStep(float seconds, MascotFace face) : Step
    {
        public override string Describe() => $"hover {seconds:0.0}s";
        public override void Begin(MascotActor actor) => actor.Model.SetFace(face);
        public override bool Update(MascotActor actor, float dt) { actor.Hold(actor.Position - actor.Velocity * dt, dt); return Elapsed >= seconds; }
    }

    private sealed class SayStep(string words, float seconds) : Step
    {
        private Vector2 _spot;
        public override string Describe() => $"say {words.Length} characters for {seconds:0.0}s";
        public override void Begin(MascotActor actor) { _spot = actor.Position; actor.Speech = words; actor.SpeechStarted = actor.Time; actor._yawTarget = 0.15f; }
        public override bool Update(MascotActor actor, float dt)
        {
            actor.Hold(_spot, dt);
            // Talking: the mouth opens and closes for the first part of the time.
            actor.Model.SetMouthOpen(Elapsed < seconds * 0.6f && MathF.Sin(Elapsed * 18) > 0);
            return Elapsed >= seconds;
        }
        public override void End(MascotActor actor) { actor.Speech = null; actor.Model.SetMouthOpen(false); }
    }

    /// <summary>
    /// A spot <paramref name="reach"/> pixels to one side of <paramref name="target"/> (the side it's on already, unless
    /// that's off the layer), a little above it, or below it when above would put its head off the top. Returns the
    /// spot and which side (-1 left of the target, 1 right).
    /// </summary>
    private (Vector2 Spot, int Side) Beside(Vector2 target, float reach)
    {
        var side = Position.X <= target.X ? -1 : 1;
        if (Area.X > 0)
        {
            var margin = Scale * 0.8f;
            if (target.X + side * reach < margin || target.X + side * reach > Area.X - margin) side = -side;
        }
        var y = target.Y - Height * 0.15f;
        if (y - Scale * 1.5f < 0) y = target.Y + Height * 0.75f;
        if (Area.Y > 0 && y + Scale * CentreHeight > Area.Y) y = Area.Y - Scale * CentreHeight;
        return (new Vector2(target.X + side * reach, y), side);
    }

    /// <summary>The size of the layer it flies over (zero when unknown); set by the layer each frame.</summary>
    public Vector2 Area { get; set; }

    private sealed class PointStep(Vector2 target, float seconds, string? words) : Step
    {
        private Vector2 _spot;
        private float _arrived = -1;
        public override string Describe() => $"point at {target} for {seconds:0.0}s{(words != null ? $", saying {words.Length} characters" : "")}";
        public override void Begin(MascotActor actor)
        {
            // Beside the target, at arm's length plus a little.
            var (spot, side) = actor.Beside(target, actor.Height * 0.9f);
            _spot = spot;
            actor._yawTarget = -side * 0.5f;
        }
        public override bool Update(MascotActor actor, float dt)
        {
            actor.Steer(_spot, dt);
            actor.Aim(target);
            if (_arrived < 0 && Vector2.Distance(actor.Position, _spot) < 12)
            {
                _arrived = Elapsed;
                if (words != null) { actor.Speech = words; actor.SpeechStarted = actor.Time; }
            }
            if (_arrived < 0) return false;
            if (words != null) actor.Model.SetMouthOpen(Elapsed - _arrived < seconds * 0.6f && MathF.Sin(Elapsed * 18) > 0);
            return Elapsed - _arrived >= seconds;
        }
        public override void End(MascotActor actor)
        {
            actor.Aim(null);
            if (words == null) return;
            actor.Speech = null;
            actor.Model.SetMouthOpen(false);
        }
    }

    private sealed class TapStep(Vector2 target) : Step
    {
        private Vector2 _spot;
        private float _arrived = -1;
        private bool _tapped;
        public override string Describe() => $"tap {target}";
        public override void Begin(MascotActor actor)
        {
            var (spot, side) = actor.Beside(target, actor.Height * 0.55f);
            _spot = spot;
            actor._yawTarget = -side * 0.5f;
        }
        public override bool Update(MascotActor actor, float dt)
        {
            actor.Steer(_spot, dt);
            if (_arrived < 0 && Vector2.Distance(actor.Position, _spot) < 8) _arrived = Elapsed;
            if (_arrived < 0) { actor.Aim(target + new Vector2(0, -actor.Height * 0.3f)); return false; }
            var t = Elapsed - _arrived;
            // Reach in, press, and back out.
            var press = t < 0.25f ? t / 0.25f : t < 0.45f ? 1 : Math.Max(0, 1 - (t - 0.45f) / 0.3f);
            actor.Aim(Vector2.Lerp(target + new Vector2(0, -actor.Height * 0.3f), target, press));
            if (t >= 0.25f && !_tapped)
            {
                _tapped = true;
                actor.LastTap = (target, actor.Time);
                actor.Face(MascotFace.Happy, 0.6f);
            }
            return t > 0.8f;
        }
        public override void End(MascotActor actor) => actor.Aim(null);
    }

    private sealed class DanceStep(Vector2 feet, float seconds) : Step
    {
        private bool _landed;
        public override string Describe() => $"dance on {feet} for {seconds:0.0}s";
        public override bool Update(MascotActor actor, float dt)
        {
            var centre = feet - new Vector2(0, CentreHeight * actor.Scale);
            if (!_landed)
            {
                if (actor.Steer(centre, dt) < 3 && actor.Velocity.Length() < 30) { _landed = true; Elapsed = 0; actor.Face(MascotFace.Happy, seconds); }
                return false;
            }
            actor.Standing = true;
            actor.Velocity = Vector2.Zero;
            var beat = Elapsed * MathF.PI * 2 * 1.6f;
            actor.Position = centre + new Vector2(MathF.Sin(beat / 2) * actor.Scale * 0.15f, -MathF.Abs(MathF.Sin(beat)) * actor.Scale * 0.12f);
            actor._yawTarget = MathF.Sin(beat / 2) * 0.6f;
            actor.Model.Body.Rotation = new Vector3(0, 0, MathF.Sin(beat) * 0.15f);
            MascotModel.PointArm(actor.Model.ArmLeft, new Vector3(-0.6f, MathF.Sin(beat) > 0 ? 1 : 0.2f, 0.2f));
            MascotModel.PointArm(actor.Model.ArmRight, new Vector3(0.6f, MathF.Sin(beat) > 0 ? 0.2f : 1, 0.2f));
            actor.Model.HipLeft.Rotation = new Vector3(MathF.Max(0, MathF.Sin(beat)) * -0.5f, 0, 0);
            actor.Model.HipRight.Rotation = new Vector3(MathF.Max(0, -MathF.Sin(beat)) * -0.5f, 0, 0);
            return Elapsed >= seconds;
        }
        public override void End(MascotActor actor)
        {
            actor.Model.Body.Rotation = Vector3.Zero;
            actor.Aim(null);
            actor.Velocity = new Vector2(0, -250);
        }
    }

    private sealed class FallStep(Vector2 feet, float edgeX) : Step
    {
        private int _stage;   // 0 land, 1 walk to the edge, 2 fall, 3 catch
        private float _stageTime;
        private float _floorY;
        public override string Describe() => $"fall off the edge at x {edgeX:0}";
        public override bool Update(MascotActor actor, float dt)
        {
            _stageTime += dt;
            var centreY = feet.Y - CentreHeight * actor.Scale;
            switch (_stage)
            {
                case 0:
                    if (actor.Steer(new Vector2(feet.X, centreY), dt) < 3 && actor.Velocity.Length() < 30) { _stage = 1; _stageTime = 0; }
                    return false;
                case 1:
                    // Strolls to the end, flames off, whistling.
                    actor.Standing = true;
                    var direction = MathF.Sign(edgeX - actor.Position.X);
                    actor._yawTarget = direction * 1.2f;
                    actor.Position = new Vector2(actor.Position.X + direction * actor.Scale * 0.9f * dt, centreY);
                    actor.Velocity = new Vector2(direction * actor.Scale * 0.9f, 0);
                    var step = MathF.Sin(_stageTime * 9);
                    actor.Model.HipLeft.Rotation = new Vector3(step * 0.45f, 0, 0);
                    actor.Model.HipRight.Rotation = new Vector3(-step * 0.45f, 0, 0);
                    if (MathF.Abs(actor.Position.X - edgeX) < actor.Scale * 0.2f) { _stage = 2; _stageTime = 0; actor.Face(MascotFace.Surprised, 1.4f); _floorY = centreY; }
                    return false;
                case 2:
                    // Over the edge: a startled pause, then down, arms up, tumbling.
                    actor.Standing = _stageTime < 0.35f;
                    if (_stageTime < 0.35f) { MascotModel.PointArm(actor.Model.ArmLeft, new Vector3(-0.7f, 1, 0)); MascotModel.PointArm(actor.Model.ArmRight, new Vector3(0.7f, 1, 0)); return false; }
                    actor.Velocity += new Vector2(0, Gravity * dt);
                    actor.Position += actor.Velocity * dt;
                    actor.Model.Body.Rotation = new Vector3(0, 0, MathF.Sin(_stageTime * 14) * 0.3f);
                    if (actor.Position.Y > _floorY + actor.Height * 1.6f) { _stage = 3; _stageTime = 0; actor.Face(MascotFace.Squeeze, 0.8f); }
                    return false;
                default:
                    // The jetpack kicks in and catches it.
                    actor.Model.Body.Rotation = Vector3.Zero;
                    actor.Aim(null);
                    var stop = actor.Velocity.Y > 0 ? actor.Velocity with { Y = MathF.Max(0, actor.Velocity.Y - MaxAcceleration * 1.8f * dt) } : actor.Velocity;
                    actor.Velocity = stop;
                    actor.Position += actor.Velocity * dt;
                    if (actor.Velocity.Y <= 0.5f) { actor.Face(MascotFace.Happy, 1.2f); return true; }
                    return false;
            }
        }
    }

    private sealed class CelebrateStep : Step
    {
        private Vector2 _spot;
        public override string Describe() => "celebrate";
        public override void Begin(MascotActor actor) { _spot = actor.Position; actor.Face(MascotFace.Happy, 1.6f); }
        public override bool Update(MascotActor actor, float dt)
        {
            // A loop-the-loop.
            var a = Elapsed / 1.2f * MathF.PI * 2;
            var r = actor.Height * 0.45f;
            actor.Position = _spot + new Vector2(MathF.Sin(a) * r, -(1 - MathF.Cos(a)) * r);
            actor.Velocity = new Vector2(MathF.Cos(a), MathF.Sin(a)) * r * MathF.PI * 2 / 1.2f;
            MascotModel.PointArm(actor.Model.ArmLeft, new Vector3(-0.5f, 1, 0));
            MascotModel.PointArm(actor.Model.ArmRight, new Vector3(0.5f, 1, 0));
            return Elapsed >= 1.2f;
        }
        public override void End(MascotActor actor) { actor.Aim(null); actor.Velocity = Vector2.Zero; }
    }
}
