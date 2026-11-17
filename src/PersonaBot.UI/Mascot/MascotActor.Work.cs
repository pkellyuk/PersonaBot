using System.Diagnostics;
using System.Numerics;

namespace PersonaBot.Mascot;

/// <summary>
/// The bot at work off-screen: while its AI writes code, runs commands, reads files, plans or thinks (no mouse or
/// keyboard on the desktop to act out), it acts out that kind of work with a random run of small moves (bursts of
/// typing, a hand to the chin, glancing about, tinkering with a spanner, cranking a handle, holding a page up to read),
/// and now and then a little tag over its head ("&lt;/&gt;", "$_", "…"). Each move lasts a second or few and the next is
/// picked at random for the kind of work, so it never loops the same way. The owner (companion or guide) still decides
/// where it hovers; this only moves its arms, body, face and tag.
/// </summary>
public sealed partial class MascotActor
{
    /// <summary>The kinds of work it acts out.</summary>
    public enum Work
    {
        Code,
        Run,
        Read,
        Plan,
        Think
    }

    private enum Move
    {
        Type,
        Ponder,
        Glance,
        Tinker,
        Crank,
        Jab,
        Scan,
        Tick,
        LookUp
    }

    private static readonly Random Dice = new();

    private Work? _work;
    private float _workLeft;
    private Move _move = Move.Ponder;
    private float _moveLeft;
    private float _moveTime;
    private float _glanceSide = 1;

    /// <summary>A small tag over its head while it works ("&lt;/&gt;"), or null.</summary>
    public string? Tag { get; private set; }

    /// <summary>When the tag appeared (its <see cref="Time"/>), for its fade.</summary>
    public float TagStarted { get; private set; }

    private float _tagLeft;

    /// <summary>
    /// It's doing <paramref name="work"/> now (called every frame while it is): it carries on acting it out for a
    /// moment after the last call, so short gaps between tool calls don't make it freeze.
    /// </summary>
    public void AtWork(Work work)
    {
        if (_work != work)
        {
            Trace.WriteLine($"MascotActor.AtWork: {Name} at work: {work}");
            _work = work;
            _moveLeft = 0;
        }
        _workLeft = 0.8f;
    }

    /// <summary>Acts out the work, if any (from Update, when nothing is queued).</summary>
    private void ActOutWork(float dt)
    {
        if (_tagLeft > 0 && (_tagLeft -= dt) <= 0) Tag = null;
        if (_work is not { } work) return;
        _workLeft -= dt;
        // Pointing at something (Guide Me): that's what its arms are for just now.
        if (PointTarget != null) return;
        if (_workLeft <= 0)
        {
            // Done: arms and body back to rest.
            _work = null;
            _typing = 0;
            if (!_pondering) Model.Body.Rotation = Vector3.Zero;
            return;
        }
        _moveLeft -= dt;
        _moveTime += dt;
        if (_moveLeft <= 0) NextMove(work);
        switch (_move)
        {
            case Move.Type:
                _typing = Math.Max(_typing, 0.2f);
                break;
            case Move.Ponder:
                // Hand to chin, a slow sway, eyes up.
                MascotModel.PointArm(Model.ArmRight, new Vector3(-0.45f, 0.75f, 0.5f));
                Model.Body.Rotation = new Vector3(0, 0, MathF.Sin(Time * 1.6f) * 0.06f);
                break;
            case Move.LookUp:
                MascotModel.PointArm(Model.ArmLeft, new Vector3(-0.2f, 0.9f, 0.3f));
                Model.Body.Rotation = new Vector3(-0.12f, 0, 0);
                break;
            case Move.Glance:
                // A look to one side, then the other.
                _yawTarget = _glanceSide * (_moveTime < 0.6f ? 0.6f : -0.6f);
                break;
            case Move.Tinker:
                // Spanner in hand: a quick wiggle at something in front.
                var twist = MathF.Sin(_moveTime * 14) * 0.35f;
                MascotModel.PointArm(Model.ArmRight, new Vector3(0.35f + twist, -0.1f, 0.9f));
                MascotModel.PointArm(Model.ArmLeft, new Vector3(-0.3f, -0.2f, 0.9f));
                break;
            case Move.Crank:
                // Turning a handle: the hand goes round in a circle.
                var angle = _moveTime * 7;
                MascotModel.PointArm(Model.ArmRight, new Vector3(0.3f + MathF.Cos(angle) * 0.25f, MathF.Sin(angle) * 0.35f, 0.85f));
                break;
            case Move.Jab:
                // A press of a big button in front.
                var push = _moveTime % 0.7f < 0.25f ? 1 : 0;
                MascotModel.PointArm(Model.ArmRight, new Vector3(0.1f, -0.15f, 0.6f + push * 0.4f));
                break;
            case Move.Scan:
                // A page held up in both hands, head going along the lines.
                MascotModel.PointArm(Model.ArmLeft, new Vector3(-0.25f, 0.25f, 0.9f));
                MascotModel.PointArm(Model.ArmRight, new Vector3(0.25f, 0.25f, 0.9f));
                _yawTarget = MathF.Sin(_moveTime * 2.2f) * 0.35f;
                break;
            case Move.Tick:
                // Ticking things off: a little flick down, then up again.
                var flick = MathF.Sin(_moveTime * 9) > 0.6f ? -0.35f : 0.1f;
                MascotModel.PointArm(Model.ArmRight, new Vector3(0.25f, flick, 0.8f));
                break;
        }
    }

    /// <summary>Picks the next move for the kind of work, at random (weighted), and sometimes a tag to go with it.</summary>
    private void NextMove(Work work)
    {
        (Move Move, int Weight, float Min, float Max)[] moves = work switch
        {
            Work.Code => [(Move.Type, 6, 1.6f, 3.6f), (Move.Ponder, 2, 1.2f, 2.2f), (Move.Glance, 2, 1.0f, 1.3f), (Move.Tinker, 2, 1.0f, 1.8f)],
            Work.Run => [(Move.Crank, 4, 1.4f, 2.4f), (Move.Jab, 2, 1.0f, 1.6f), (Move.Type, 3, 1.2f, 2.2f), (Move.Glance, 2, 1.0f, 1.3f)],
            Work.Read => [(Move.Scan, 6, 2.0f, 3.5f), (Move.Ponder, 3, 1.2f, 2.0f), (Move.Glance, 1, 1.0f, 1.3f)],
            Work.Plan => [(Move.Tick, 4, 1.4f, 2.4f), (Move.Ponder, 3, 1.2f, 2.0f), (Move.LookUp, 2, 1.0f, 1.6f)],
            _ => [(Move.Ponder, 5, 1.5f, 3.0f), (Move.LookUp, 3, 1.0f, 2.0f), (Move.Glance, 2, 1.0f, 1.3f)]
        };
        var roll = Dice.Next(moves.Sum(m => m.Weight));
        var pick = moves[^1];
        foreach (var move in moves)
        {
            if (roll < move.Weight)
            {
                pick = move;
                break;
            }
            roll -= move.Weight;
        }
        // Clear what the last move set before the next takes over.
        if (_move is Move.Ponder or Move.LookUp && !_pondering) Model.Body.Rotation = Vector3.Zero;
        if (_move == Move.Type && pick.Move != Move.Type) _typing = 0;
        _move = pick.Move;
        _moveTime = 0;
        _moveLeft = pick.Min + (float)Dice.NextDouble() * (pick.Max - pick.Min);
        _glanceSide = Dice.Next(2) == 0 ? -1 : 1;
        if (_move is Move.Type or Move.Tinker && Dice.Next(4) == 0) Face(MascotFace.Happy, 0.6f);
        // Now and then, a tag of what it's at.
        if (Dice.Next(3) != 0) return;
        string[] tags = work switch
        {
            Work.Code => ["</>", "{ }", "( );", "=>", "#!"],
            Work.Run => ["$_", ">_", "run", "..."],
            Work.Read => ["...", "txt", "a-z"],
            Work.Plan => ["1.", "[x]", "[ ]"],
            _ => ["...", "?", "hmm"]
        };
        Tag = tags[Dice.Next(tags.Length)];
        TagStarted = Time;
        _tagLeft = 1.4f;
    }
}
