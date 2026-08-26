using Automaton.Core.Services;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Automaton.WindowsDirector.Rendering;

/// <summary>
/// Where the viewer is standing and which way they are facing.
///
/// Split out of <see cref="SpatialSceneRenderer"/> when the scene gained a second panel:
/// with one panel the camera could be a constant, but a workspace you can walk around
/// needs the view to be state, and state that several things read - the renderer to draw,
/// the picking to build a ray, the input to move it - is better as its own object than as
/// four fields and a comment.
///
/// Yaw-then-pitch, with roll deliberately absent. A first-person view that can roll makes
/// people ill and there is nothing here worth tilting your head at.
/// </summary>
public sealed class SceneCamera
{
    /// <summary>
    /// Vertical field of view. Unchanged from the single-panel scene, so the perspective
    /// - how much the panel foreshortens as it turns - looks exactly as it did.
    /// </summary>
    private const float FieldOfViewDegrees = 47f;

    private const float NearPlane = 0.1f;
    private const float FarPlane = 120f;

    /// <summary>
    /// Just short of straight up and straight down. Reaching either exactly makes the
    /// view direction parallel to <see cref="Vector3.Up"/> and the look-at matrix
    /// degenerate, which shows up as the whole scene flipping over.
    /// </summary>
    private const float MaximumPitch = 1.52f;

    /// <summary>World units per second while walking.</summary>
    private const float WalkSpeed = 6.2f;

    /// <summary>Multiplier while shift is held.</summary>
    private const float RunMultiplier = 2.6f;

    /// <summary>
    /// Degrees turned per pixel of mouse movement at 100% sensitivity.
    ///
    /// An eighth of a degree per pixel puts a full turn at about 2,900 pixels, which is
    /// close to what shooters ship as a middling default and is the number the settings
    /// screen's percentage is a percentage of.
    /// </summary>
    private const float DegreesPerPixel = 0.125f;

    /// <summary>How far the viewer may wander, so a slipped keypress cannot lose the scene.</summary>
    private static readonly Vector3 MinimumPosition = new(-34f, -2.2f, -26f);
    private static readonly Vector3 MaximumPosition = new(34f, 14f, 38f);

    private Vector3 _homePosition;
    private float _homeYaw;
    private float _homePitch;

    private Vector3 _position;
    private float _yaw;
    private float _pitch;

    public SceneCamera()
    {
        AutomatonDebug.LogInfo("SceneCamera: Constructor entry");

        // Derived from an eye and a target rather than written as angles, so the resting
        // composition can be adjusted by saying where to stand and what to look at - and
        // so it is provable that it matches the framing the scene had before it could move.
        SetHome(new Vector3(1.05f, 0.55f, 13.6f), new Vector3(0.35f, 0.05f, 0f));
        Reset();

        AutomatonDebug.LogInfo(
            $"SceneCamera: Constructor exit - home yaw={_homeYaw:F3}, pitch={_homePitch:F3}");
    }

    public Vector3 Position => _position;

    /// <summary>Radians about the vertical axis. Zero looks down negative Z.</summary>
    public float Yaw => _yaw;

    /// <summary>Radians above the horizon, positive looking up.</summary>
    public float Pitch => _pitch;

    /// <summary>The unit vector the viewer is facing, pitch included.</summary>
    public Vector3 Forward => new(
        -MathF.Sin(_yaw) * MathF.Cos(_pitch),
        MathF.Sin(_pitch),
        -MathF.Cos(_yaw) * MathF.Cos(_pitch));

    /// <summary>
    /// The direction walking treats as forward: the facing flattened onto the floor.
    ///
    /// Without the flattening, looking at the ceiling and pressing W would lift the viewer
    /// off the floor, which is not what W means to anyone who has played a game.
    /// </summary>
    public Vector3 WalkForward => new(-MathF.Sin(_yaw), 0f, -MathF.Cos(_yaw));

    public Vector3 WalkRight => new(MathF.Cos(_yaw), 0f, -MathF.Sin(_yaw));

    public Matrix View => Matrix.CreateLookAt(_position, _position + Forward, Vector3.Up);

    public Matrix Projection(Viewport viewport) => Matrix.CreatePerspectiveFieldOfView(
        MathHelper.ToRadians(FieldOfViewDegrees),
        Math.Max(0.5f, viewport.AspectRatio),
        NearPlane,
        FarPlane);

    /// <summary>Returns the viewer to the resting composition.</summary>
    public void Reset()
    {
        _position = _homePosition;
        _yaw = _homeYaw;
        _pitch = _homePitch;

        AutomatonDebug.LogInfo($"SceneCamera.Reset: back to {_position}, yaw={_yaw:F3}, pitch={_pitch:F3}");
    }

    /// <summary>Turns the view from mouse movement, in pixels.</summary>
    /// <param name="sensitivityPercent">The settings value; 100 is the shipped default.</param>
    public void Look(int deltaX, int deltaY, int sensitivityPercent)
    {
        if (deltaX == 0 && deltaY == 0)
        {
            return;
        }

        var scale = MathHelper.ToRadians(DegreesPerPixel) * Math.Max(1, sensitivityPercent) / 100f;

        // Moving the mouse right turns right, which is a decreasing yaw under this
        // convention, and moving it down looks down.
        _yaw -= deltaX * scale;
        _pitch -= deltaY * scale;
        _pitch = Math.Clamp(_pitch, -MaximumPitch, MaximumPitch);

        _yaw = MathHelper.WrapAngle(_yaw);
    }

    /// <summary>
    /// Walks the viewer, in the axes a keyboard supplies them.
    /// </summary>
    /// <param name="forward">+1 for W, -1 for S.</param>
    /// <param name="right">+1 for D, -1 for A.</param>
    /// <param name="up">+1 for E, -1 for Q.</param>
    /// <param name="seconds">Frame time, so speed does not depend on the frame rate.</param>
    /// <param name="running">True while shift is held.</param>
    public void Walk(float forward, float right, float up, float seconds, bool running)
    {
        if (seconds <= 0f)
        {
            return;
        }

        var direction = WalkForward * forward + WalkRight * right + Vector3.Up * up;
        if (direction.LengthSquared() <= 0.0001f)
        {
            return;
        }

        // Normalised so that holding two keys does not travel faster diagonally than
        // holding one travels straight.
        direction.Normalize();

        var speed = WalkSpeed * (running ? RunMultiplier : 1f) * seconds;
        _position += direction * speed;
        _position = Vector3.Clamp(_position, MinimumPosition, MaximumPosition);
    }

    /// <summary>Moves the viewer along the facing, for a wheel notch.</summary>
    public void Dolly(int wheelDelta)
    {
        if (wheelDelta == 0)
        {
            return;
        }

        _position += Forward * (wheelDelta / 120f * 0.6f);
        _position = Vector3.Clamp(_position, MinimumPosition, MaximumPosition);
    }

    private void SetHome(Vector3 eye, Vector3 target)
    {
        var direction = target - eye;
        if (direction.LengthSquared() <= 0.0001f)
        {
            AutomatonDebug.LogError("SceneCamera.SetHome: the eye and the target are the same point");
            return;
        }

        direction.Normalize();

        _homePosition = eye;
        _homePitch = MathF.Asin(Math.Clamp(direction.Y, -1f, 1f));
        _homeYaw = MathF.Atan2(-direction.X, -direction.Z);
    }
}
