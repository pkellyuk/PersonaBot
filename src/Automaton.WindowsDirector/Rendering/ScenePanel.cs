using Automaton.Core.Services;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Automaton.WindowsDirector.Rendering;

/// <summary>
/// One flat surface hanging in the scene, showing a 2D image at a place and an angle.
///
/// This is the generalisation of what used to be a handful of <c>_panel*</c> fields on
/// <see cref="SpatialSceneRenderer"/>. The maths is unchanged - the same quad, the same
/// ray-plane intersection, the same clamps - but there are two of these now and there is
/// no reason there could not be more, so the placement and the pixel mapping travel with
/// the panel rather than being the renderer's private business.
///
/// The pixel mapping is the important part. Every existing hit test in the client is
/// written against a plain 2D surface, and it keeps working because a click is turned back
/// into a pixel on that surface before anything else looks at it.
/// </summary>
public sealed class ScenePanel
{
    private readonly Vector3 _homePosition;
    private readonly float _homeYaw;
    private readonly Vector3 _minimumPosition;
    private readonly Vector3 _maximumPosition;
    private readonly float _minimumYaw;
    private readonly float _maximumYaw;

    private Vector3 _position;
    private float _yaw;

    /// <param name="name">Names the panel in logs. Not drawn.</param>
    /// <param name="pixelWidth">Width of the 2D surface this panel shows.</param>
    /// <param name="pixelHeight">Height of the 2D surface this panel shows.</param>
    /// <param name="width">How wide the panel is in the world; the height follows the aspect.</param>
    public ScenePanel(
        string name,
        int pixelWidth,
        int pixelHeight,
        float width,
        Vector3 homePosition,
        float homeYaw,
        Vector3 minimumPosition,
        Vector3 maximumPosition,
        float yawLimit)
    {
        AutomatonDebug.LogInfo($"ScenePanel: Constructor entry - name={name}, pixels={pixelWidth}x{pixelHeight}");

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A panel must be named.", nameof(name));
        }

        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pixelWidth),
                $"A panel's surface must have a positive size, got {pixelWidth}x{pixelHeight}.");
        }

        if (width <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "A panel must have a positive world width.");
        }

        Name = name;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        Width = width;

        _homePosition = homePosition;
        _homeYaw = homeYaw;
        _minimumPosition = minimumPosition;
        _maximumPosition = maximumPosition;
        _minimumYaw = -Math.Abs(yawLimit);
        _maximumYaw = Math.Abs(yawLimit);

        ResetPlacement();

        AutomatonDebug.LogInfo($"ScenePanel: Constructor exit - name={name}");
    }

    public string Name { get; }

    public int PixelWidth { get; }

    public int PixelHeight { get; }

    /// <summary>World width. The height is derived so the image is never stretched.</summary>
    public float Width { get; }

    public float Height => Width * PixelHeight / PixelWidth;

    /// <summary>What to draw on it, or null to draw nothing at all.</summary>
    public Texture2D? Texture { get; set; }

    /// <summary>False hides the panel and takes it out of picking entirely.</summary>
    public bool Visible { get; set; } = true;

    public Matrix World => Matrix.CreateRotationY(_yaw) * Matrix.CreateTranslation(_position);

    /// <summary>Returns the panel to where it was composed to sit.</summary>
    public void ResetPlacement()
    {
        _position = _homePosition;
        _yaw = _homeYaw;
    }

    /// <summary>Slides the panel across the viewer's frame, from a pointer drag.</summary>
    public void Move(int deltaX, int deltaY, Viewport viewport)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0)
        {
            AutomatonDebug.LogWarning($"ScenePanel.Move: {Name} has no viewport to move within");
            return;
        }

        var scale = 8.5f / viewport.Height;
        _position.X = Math.Clamp(_position.X + deltaX * scale, _minimumPosition.X, _maximumPosition.X);
        _position.Y = Math.Clamp(_position.Y - deltaY * scale, _minimumPosition.Y, _maximumPosition.Y);
    }

    /// <summary>Pushes the panel away from or toward the viewer, one wheel notch at a time.</summary>
    public void ChangeDepth(int wheelDelta)
    {
        _position.Z = Math.Clamp(
            _position.Z + wheelDelta / 120f * 0.22f,
            _minimumPosition.Z,
            _maximumPosition.Z);
    }

    /// <summary>Turns the panel about its own vertical axis.</summary>
    public void ChangeYaw(float radians)
    {
        _yaw = Math.Clamp(_yaw + radians, _minimumYaw, _maximumYaw);
    }

    /// <summary>
    /// Intersects a ray with the panel's plane and turns the hit into a pixel on the 2D
    /// surface. This is what keeps every existing hit test in the client unchanged.
    /// </summary>
    /// <param name="origin">Where the ray starts, in world space.</param>
    /// <param name="direction">Unit vector along the ray.</param>
    /// <param name="pixel">The pixel hit, when this returns true.</param>
    /// <param name="distance">How far along the ray the hit is, for choosing the nearest panel.</param>
    public bool TryPick(Vector3 origin, Vector3 direction, out Point pixel, out float distance)
    {
        pixel = new Point(-1, -1);
        distance = float.MaxValue;

        if (!Visible)
        {
            return false;
        }

        var world = World;
        var planePoint = Vector3.Transform(Vector3.Zero, world);
        var planeNormal = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, world));

        var denominator = Vector3.Dot(direction, planeNormal);
        if (Math.Abs(denominator) < 0.0001f)
        {
            // The ray runs along the panel's face. There is no single point to name.
            return false;
        }

        var hitDistance = Vector3.Dot(planePoint - origin, planeNormal) / denominator;
        if (hitDistance < 0f)
        {
            // The plane is behind the viewer.
            return false;
        }

        var hit = origin + direction * hitDistance;
        var local = Vector3.Transform(hit, Matrix.Invert(world));

        var u = local.X / Width + 0.5f;
        var v = 0.5f - local.Y / Height;
        if (u < 0f || u > 1f || v < 0f || v > 1f)
        {
            return false;
        }

        pixel = new Point(
            Math.Clamp((int)(u * PixelWidth), 0, PixelWidth - 1),
            Math.Clamp((int)(v * PixelHeight), 0, PixelHeight - 1));
        distance = hitDistance;
        return true;
    }
}
