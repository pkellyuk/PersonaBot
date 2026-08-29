using Automaton.Core.Services;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Automaton.WindowsDirector.Rendering;

/// <summary>The calm visual modes presented by TAL NINE THOUSAND.</summary>
public enum AvatarState
{
    Idle,
    Listening,
    Thinking,
    Speaking,
    Offline
}

/// <summary>
/// Draws the Director's spatial shell and projects the existing 2D application onto a
/// movable plane. The conversation remains a normal pixel surface; only its presentation
/// and the mapping of the pointer into it are three-dimensional.
/// </summary>
public sealed class SpatialSceneRenderer : IDisposable
{
    /// <summary>The conversation surface's pixel size. Every existing hit test is in these.</summary>
    public const int PanelPixelWidth = 1000;
    public const int PanelPixelHeight = 720;

    /// <summary>The room panel's surface: the camera frame plus a caption strip beneath it.</summary>
    public const int RoomPixelWidth = 640;
    public const int RoomPixelHeight = 400;

    private const float PanelWidth = 7.8f;
    private const float RoomPanelWidth = 5.0f;
    private const float PanelYawLimit = 0.62f;
    private const float DragYawRadiansPerPixel = 0.0065f;
    private const float WheelYawRadiansPerNotch = 0.055f;

    private readonly GraphicsDevice _graphicsDevice;
    private readonly BasicEffect _effect;
    private readonly Texture2D _radialGlow;
    private readonly Texture2D _verticalFade;
    private readonly float[] _avatarStateWeights = new float[Enum.GetValues<AvatarState>().Length];

    /// <summary>
    /// Every panel in the scene, nearest-hit-wins for picking and drawn in this order.
    ///
    /// A list rather than two fields because picking, resetting and moving all want "the
    /// panels" and none of them care which is which - only <see cref="Conversation"/> and
    /// <see cref="Room"/> as named handles do.
    /// </summary>
    private readonly List<ScenePanel> _panels = [];

    private bool _disposed;

    private double _lastAvatarElapsedMilliseconds = -1;

    private Matrix _view;
    private Matrix _projection;

    public SpatialSceneRenderer(GraphicsDevice graphicsDevice)
    {
        _graphicsDevice = graphicsDevice ?? throw new ArgumentNullException(nameof(graphicsDevice));
        _effect = new BasicEffect(graphicsDevice)
        {
            LightingEnabled = false,
            FogEnabled = false
        };

        _radialGlow = BuildRadialGlow(graphicsDevice);
        _verticalFade = BuildVerticalFade(graphicsDevice);
        _avatarStateWeights[(int)AvatarState.Offline] = 1f;

        Camera = new SceneCamera();

        // The conversation opens toward TAL on its right, making the two elements feel
        // like one workspace rather than parallel billboards.
        Conversation = new ScenePanel(
            "conversation",
            PanelPixelWidth,
            PanelPixelHeight,
            PanelWidth,
            new Vector3(-1.85f, 0.12f, 0.35f),
            0.14f,
            new Vector3(-6.4f, -1.15f, -1.7f),
            new Vector3(4.2f, 1.25f, 2.0f),
            PanelYawLimit);

        // Beyond TAL rather than beside the conversation: the conversation panel is wide,
        // and anything placed to its left in the resting view lands on top of it.
        Room = new ScenePanel(
            "room",
            RoomPixelWidth,
            RoomPixelHeight,
            RoomPanelWidth,
            new Vector3(8.35f, 0.55f, -1.6f),
            -0.46f,
            new Vector3(2.0f, -1.4f, -6.0f),
            new Vector3(14.0f, 4.0f, 2.0f),
            PanelYawLimit);

        _panels.Add(Conversation);
        _panels.Add(Room);
    }

    /// <summary>Where the viewer is standing. Moved by the fly controls.</summary>
    public SceneCamera Camera { get; }

    /// <summary>The conversation surface. Always visible; it is the application.</summary>
    public ScenePanel Conversation { get; }

    /// <summary>The room camera's latest frame and its caption.</summary>
    public ScenePanel Room { get; }

    /// <summary>Returns every panel and the viewer to the resting composition.</summary>
    public void ResetScene()
    {
        foreach (var panel in _panels)
        {
            panel.ResetPlacement();
        }

        Camera.Reset();
    }

    /// <summary>Rotates a panel horizontally from a middle-button pointer drag.</summary>
    public static void RotateFromDrag(ScenePanel panel, int deltaX)
    {
        if (panel == null)
        {
            AutomatonDebug.LogError("SpatialSceneRenderer.RotateFromDrag: panel is null");
            return;
        }

        panel.ChangeYaw(deltaX * DragYawRadiansPerPixel);
    }

    /// <summary>Rotates a panel horizontally by one restrained step per wheel notch.</summary>
    public static void RotateFromWheel(ScenePanel panel, int wheelDelta)
    {
        if (panel == null)
        {
            AutomatonDebug.LogError("SpatialSceneRenderer.RotateFromWheel: panel is null");
            return;
        }

        panel.ChangeYaw(wheelDelta / 120f * WheelYawRadiansPerNotch);
    }

    public void Draw(AvatarState avatarState, double elapsedMilliseconds)
    {
        UpdateCamera(_graphicsDevice.Viewport);

        _graphicsDevice.BlendState = BlendState.AlphaBlend;
        _graphicsDevice.DepthStencilState = DepthStencilState.Default;
        _graphicsDevice.RasterizerState = RasterizerState.CullNone;
        _graphicsDevice.SamplerStates[0] = SamplerState.LinearClamp;

        DrawBackdrop(elapsedMilliseconds);
        DrawGrid(elapsedMilliseconds);
        DrawAvatar(avatarState, elapsedMilliseconds);

        foreach (var panel in _panels)
        {
            if (!panel.Visible || panel.Texture == null)
            {
                continue;
            }

            DrawPanelGlow(panel);
            DrawPanel(panel);
            DrawPanelFrame(panel, elapsedMilliseconds);
        }
    }

    /// <summary>
    /// Finds the panel a screen point lands on, and the pixel it lands on.
    ///
    /// Nearest hit wins, so a panel dragged in front of another is the one that answers -
    /// which is what anyone would expect of something they just moved closer.
    /// </summary>
    public bool TryPick(Point screenPoint, Viewport viewport, out ScenePanel? panel, out Point panelPoint)
    {
        panel = null;
        panelPoint = new Point(-1, -1);

        if (viewport.Width <= 0 || viewport.Height <= 0)
        {
            return false;
        }

        UpdateCamera(viewport);

        var near = viewport.Unproject(
            new Vector3(screenPoint.X, screenPoint.Y, 0f),
            _projection,
            _view,
            Matrix.Identity);
        var far = viewport.Unproject(
            new Vector3(screenPoint.X, screenPoint.Y, 1f),
            _projection,
            _view,
            Matrix.Identity);

        var ray = far - near;
        if (ray.LengthSquared() <= 0.0001f)
        {
            return false;
        }

        ray.Normalize();

        var nearest = float.MaxValue;
        foreach (var candidate in _panels)
        {
            if (!candidate.TryPick(near, ray, out var pixel, out var distance))
            {
                continue;
            }

            if (distance >= nearest)
            {
                continue;
            }

            nearest = distance;
            panel = candidate;
            panelPoint = pixel;
        }

        return panel != null;
    }

    /// <summary>
    /// The conversation panel's pixel under a screen point, or nothing when the point is
    /// not on it.
    ///
    /// Kept as its own method because most of the client only ever asks about the
    /// conversation surface, and "did the click land on the send button" should not have
    /// to reason about which panel answered.
    /// </summary>
    public bool TryMapScreenToPanel(Point screenPoint, Viewport viewport, out Point panelPoint)
    {
        panelPoint = new Point(-1, -1);

        if (!TryPick(screenPoint, viewport, out var panel, out var pixel))
        {
            return false;
        }

        if (!ReferenceEquals(panel, Conversation))
        {
            return false;
        }

        panelPoint = pixel;
        return true;
    }

    public Vector2 ProjectAvatarLabel(Viewport viewport)
    {
        UpdateCamera(viewport);
        var projected = viewport.Project(
            new Vector3(4.05f, -2.18f, 0f),
            _projection,
            _view,
            Matrix.Identity);
        return new Vector2(projected.X, projected.Y);
    }

    /// <summary>
    /// Projects a point directly above TAL's head for a camera-facing scene caption.
    /// Text itself is drawn in the overlay, so it always faces the viewer while its
    /// anchor stays attached to the avatar as the camera moves.
    /// </summary>
    public Vector2 ProjectAvatarCaption(Viewport viewport)
    {
        UpdateCamera(viewport);
        var projected = viewport.Project(
            new Vector3(4.05f, 1.75f, -0.05f),
            _projection,
            _view,
            Matrix.Identity);
        return new Vector2(projected.X, projected.Y);
    }

    private void UpdateCamera(Viewport viewport)
    {
        _view = Camera.View;
        _projection = Camera.Projection(viewport);
    }

    private void ConfigureColorEffect(Matrix world)
    {
        _effect.World = world;
        _effect.View = _view;
        _effect.Projection = _projection;
        _effect.TextureEnabled = false;
        _effect.VertexColorEnabled = true;
    }

    private void DrawBackdrop(double elapsedMilliseconds)
    {
        var pulse = 0.5f + 0.5f * MathF.Sin((float)(elapsedMilliseconds / 4200.0));
        var upper = new Color(8, 18 + (int)(pulse * 4), 32, 255);
        var lower = new Color(3, 6, 13, 255);
        var vertices = new[]
        {
            new VertexPositionColor(new Vector3(-16f, 8f, -8f), upper),
            new VertexPositionColor(new Vector3(16f, 8f, -8f), upper),
            new VertexPositionColor(new Vector3(-16f, -7f, -8f), lower),
            new VertexPositionColor(new Vector3(16f, -7f, -8f), lower)
        };

        ConfigureColorEffect(Matrix.Identity);
        DrawTriangleStrip(vertices, 2);
    }

    private void DrawGrid(double elapsedMilliseconds)
    {
        var lines = new List<VertexPositionColor>();
        var grid = new Color(24, 91, 120, 72);
        var strong = new Color(42, 176, 210, 112);

        for (var x = -10; x <= 10; x++)
        {
            AddLine(lines, new Vector3(x, -2.72f, 4f), new Vector3(x, -2.72f, -12f), x == 0 ? strong : grid);
        }

        for (var z = 4; z >= -12; z--)
        {
            AddLine(lines, new Vector3(-10f, -2.72f, z), new Vector3(10f, -2.72f, z), z == 0 ? strong : grid);
        }

        // A slow scan crossing the floor supplies motion without competing with text.
        var scanZ = 3.5f - (float)(elapsedMilliseconds % 7000.0 / 7000.0) * 15f;
        AddLine(lines, new Vector3(-9f, -2.70f, scanZ), new Vector3(9f, -2.70f, scanZ), new Color(65, 220, 255, 165));

        ConfigureColorEffect(Matrix.Identity);
        DrawLines(lines);
    }

    private void DrawAvatar(AvatarState state, double elapsedMilliseconds)
    {
        UpdateAvatarState(state, elapsedMilliseconds);

        var idle = Weight(AvatarState.Idle);
        var listening = Weight(AvatarState.Listening);
        var thinking = Weight(AvatarState.Thinking);
        var speaking = Weight(AvatarState.Speaking);
        var offline = Weight(AvatarState.Offline);

        var breathPeriod = MathHelper.Lerp(4200f, 2400f, thinking);
        var breath = offline > 0.98f
            ? 0.5f
            : 0.5f + 0.5f * MathF.Sin(MathHelper.TwoPi * (float)elapsedMilliseconds / breathPeriod);
        var bob = (breath * 0.024f - 0.012f) * (1f - offline);
        var swayScale = (1f - offline) * (1f - listening * 0.4f) * (1f + speaking * 0.5f);
        var bodyAngle = MathHelper.ToRadians(1.2f) *
                        MathF.Sin(MathHelper.TwoPi * (float)elapsedMilliseconds / 9000f) * swayScale;
        var headAngle = MathHelper.ToRadians(0.9f) *
                        MathF.Sin(MathHelper.TwoPi * (float)elapsedMilliseconds / 6300f) * (1f - offline);
        var headBob = 0.012f * MathF.Sin(MathHelper.TwoPi * (float)elapsedMilliseconds / 2000f) * speaking;

        var glowMultiplier = 1f + speaking * 0.25f;
        var warm = Color.Lerp(Theme.Lantern, Theme.Cyan, listening * 0.6f);
        warm = Color.Lerp(warm, Theme.Slate, offline);
        var lavender = Color.Lerp(Theme.Director, Theme.Slate, offline);
        var violet = Color.Lerp(Theme.Violet, Theme.Slate, offline);
        var slate = Theme.Slate;

        var avatarAnchor = new Vector3(4.05f, -0.05f, -0.05f);

        Vector3 World(Vector3 local, bool head = false, bool fixedBase = false)
        {
            if (head)
            {
                local = RotateAround(local, new Vector2(0f, 1.16f), headAngle);
                local.Y += headBob;
            }

            if (!fixedBase)
            {
                local = RotateAround(local, new Vector2(0f, -1.62f), bodyAngle);
            }

            local.Y += bob;
            return avatarAnchor + local;
        }

        List<Vector3> WorldPath(IEnumerable<Vector3> path, bool head = false, bool fixedBase = false) =>
            path.Select(point => World(point, head, fixedBase)).ToList();

        // The aura is felt before the figure is read. Its very low alpha is deliberate.
        var auraAlpha = (int)((20f + breath * 12f + listening * 4f) * glowMultiplier * (1f - offline * 0.55f));
        DrawTexturedPlane(
            _radialGlow,
            World(new Vector3(0f, -0.10f, -0.04f)),
            2.4f,
            3.2f,
            WithAlpha(Color.Lerp(Theme.Director, Theme.Cyan, listening * 0.3f), auraAlpha),
            BlendState.Additive);

        // A quiet pool of darkness seats the ring into the luminous grid.
        DrawTexturedPlane(
            _radialGlow,
            World(new Vector3(0f, -1.63f, -0.02f), fixedBase: true),
            2.6f,
            0.30f,
            new Color(3, 6, 13, 90),
            BlendState.AlphaBlend);

        var columnTopAlpha = (int)((58f + breath * 24f) * (1f - offline * 0.5f) * glowMultiplier);
        DrawLightColumn(
            World(new Vector3(-0.15f, -0.52f, -0.01f)),
            World(new Vector3(0.15f, -0.52f, -0.01f)),
            World(new Vector3(-0.08f, -1.55f, -0.01f)),
            World(new Vector3(0.08f, -1.55f, -0.01f)),
            WithAlpha(lavender, columnTopAlpha));

        var head = BuildSuperellipse(new Vector2(0f, 1.16f), 0.28f, 0.30f, 48);
        DrawGlowRibbon(WorldPath(head, head: true), 0.028f, WithAlpha(lavender, ScaleAlpha(235, glowMultiplier)));

        var blinkScale = MathHelper.Lerp(ComputeBlinkScale(elapsedMilliseconds), 0.15f, offline);
        var eyeTilt = MathHelper.ToRadians(6f) * (1f - offline) * blinkScale;
        var eyeHalfWidth = 0.022f * MathHelper.Lerp(0.45f, 1f, blinkScale);
        var eyeAlpha = (int)MathHelper.Lerp(90f, 245f, 1f - offline);
        foreach (var eye in BuildEyes(eyeTilt))
        {
            DrawGlowRibbon(
                WorldPath(eye, head: true),
                eyeHalfWidth,
                WithAlpha(warm, ScaleAlpha(eyeAlpha, glowMultiplier)),
                haloScale: 4f,
                haloAlphaScale: 0.25f);
        }

        var shoulders = BuildBezier(
            new Vector3(-0.54f, 0.44f, 0f),
            new Vector3(0f, 0.22f, 0f),
            new Vector3(0.54f, 0.44f, 0f),
            16);
        DrawGlowRibbon(WorldPath(shoulders), 0.026f, WithAlpha(violet, ScaleAlpha(200, glowMultiplier)));

        var leftTorso = BuildBezier(
            new Vector3(-0.54f, 0.44f, 0f),
            new Vector3(-0.50f, -0.10f, 0f),
            new Vector3(-0.34f, -0.52f, 0f),
            12);
        var rightTorso = BuildBezier(
            new Vector3(0.54f, 0.44f, 0f),
            new Vector3(0.50f, -0.10f, 0f),
            new Vector3(0.34f, -0.52f, 0f),
            12);
        DrawGlowRibbon(WorldPath(leftTorso), 0.022f, WithAlpha(slate, ScaleAlpha(150, glowMultiplier)));
        DrawGlowRibbon(WorldPath(rightTorso), 0.022f, WithAlpha(slate, ScaleAlpha(150, glowMultiplier)));

        var hem = BuildEllipseArc(new Vector2(0f, -0.52f), 0.34f, 0.07f, MathF.PI, MathHelper.TwoPi, 12);
        DrawGlowRibbon(WorldPath(hem), 0.022f, WithAlpha(Color.Lerp(slate, lavender, 0.2f), ScaleAlpha(110, glowMultiplier)));

        var voiceSwell = 1f + speaking * 0.15f *
            MathF.Sin(MathHelper.TwoPi * (float)elapsedMilliseconds / 1430f);
        var coreRadius = (0.068f + breath * 0.016f) * voiceSwell;
        var coreAlpha = (int)((200f + breath * 55f) * voiceSwell * (1f - offline * 0.78f));
        var coreCentre = World(new Vector3(0f, 0.06f, 0.02f));
        DrawTexturedPlane(
            _radialGlow,
            coreCentre + new Vector3(0f, 0f, -0.01f),
            0.34f,
            0.34f,
            WithAlpha(lavender, (int)((28f + breath * 12f) * glowMultiplier * (1f - offline * 0.55f))),
            BlendState.Additive);
        DrawTexturedPlane(
            _radialGlow,
            coreCentre,
            coreRadius * 2f,
            coreRadius * 2f,
            WithAlpha(warm, ScaleAlpha(coreAlpha, glowMultiplier)),
            BlendState.Additive);

        var ringCentre = new Vector2(0f, -1.62f);
        var outerRing = BuildEllipseArc(ringCentre, 1.02f, 0.22f, 0f, MathHelper.TwoPi, 32);
        var innerRing = BuildEllipseArc(ringCentre, 0.72f, 0.14f, 0f, MathHelper.TwoPi, 32);
        var outerColour = Color.Lerp(new Color(120, 110, 190), Theme.Slate, offline);
        DrawGlowRibbon(WorldPath(outerRing, fixedBase: true), 0.024f, WithAlpha(outerColour, ScaleAlpha(80, glowMultiplier)));
        DrawGlowRibbon(WorldPath(innerRing, fixedBase: true), 0.024f, WithAlpha(lavender, ScaleAlpha(150, glowMultiplier)));

        var shimmerPeriod = idle * 12000f + listening * 8000f + thinking * 5000f +
                            speaking * 5000f + offline * 20000f;
        var shimmerStart = MathHelper.TwoPi * (float)(elapsedMilliseconds % shimmerPeriod) / shimmerPeriod;
        var shimmer = BuildEllipseArc(
            ringCentre,
            0.72f,
            0.14f,
            shimmerStart,
            shimmerStart + MathHelper.ToRadians(50f),
            12);
        DrawGlowRibbon(
            WorldPath(shimmer, fixedBase: true),
            0.030f,
            WithAlpha(Color.Lerp(Theme.Lantern, Theme.Slate, offline), ScaleAlpha((int)MathHelper.Lerp(190f, 90f, offline), glowMultiplier)));

        if (thinking > 0.01f)
        {
            var arcStart = -MathHelper.PiOver2 - MathHelper.ToRadians(90f) * (float)elapsedMilliseconds / 1000f;
            var thoughtArc = BuildEllipseArc(
                new Vector2(0f, 1.16f),
                0.40f,
                0.40f,
                arcStart,
                arcStart + MathHelper.ToRadians(100f),
                12);
            DrawGlowRibbon(
                WorldPath(thoughtArc, head: true),
                0.026f,
                WithAlpha(Theme.Amber, (int)(130f * thinking * glowMultiplier)));
        }

        // Panel rendering expects normal alpha blending after the avatar's additive passes.
        _graphicsDevice.BlendState = BlendState.AlphaBlend;
    }

    private void UpdateAvatarState(AvatarState target, double elapsedMilliseconds)
    {
        var deltaMilliseconds = _lastAvatarElapsedMilliseconds < 0
            ? 16.0
            : Math.Clamp(elapsedMilliseconds - _lastAvatarElapsedMilliseconds, 0.0, 100.0);
        _lastAvatarElapsedMilliseconds = elapsedMilliseconds;

        var smoothing = 1f - MathF.Exp(-(float)deltaMilliseconds / 250f);
        for (var index = 0; index < _avatarStateWeights.Length; index++)
        {
            var desired = index == (int)target ? 1f : 0f;
            _avatarStateWeights[index] += (desired - _avatarStateWeights[index]) * smoothing;
        }
    }

    private float Weight(AvatarState state) => _avatarStateWeights[(int)state];

    private static int ScaleAlpha(int alpha, float multiplier) =>
        Math.Clamp((int)(alpha * multiplier), 0, 255);

    private static Color WithAlpha(Color colour, int alpha) =>
        new(colour.R, colour.G, colour.B, (byte)Math.Clamp(alpha, 0, 255));

    private static Vector3 RotateAround(Vector3 point, Vector2 pivot, float angle)
    {
        if (Math.Abs(angle) < 0.00001f)
        {
            return point;
        }

        var x = point.X - pivot.X;
        var y = point.Y - pivot.Y;
        var cosine = MathF.Cos(angle);
        var sine = MathF.Sin(angle);
        return new Vector3(
            pivot.X + x * cosine - y * sine,
            pivot.Y + x * sine + y * cosine,
            point.Z);
    }

    private static IReadOnlyList<Vector3> BuildSuperellipse(
        Vector2 centre,
        float halfWidth,
        float halfHeight,
        int segments)
    {
        var path = new List<Vector3>(segments + 1);
        for (var index = 0; index <= segments; index++)
        {
            var angle = MathHelper.TwoPi * index / segments;
            var cosine = MathF.Cos(angle);
            var sine = MathF.Sin(angle);
            path.Add(new Vector3(
                centre.X + halfWidth * MathF.Sign(cosine) * MathF.Sqrt(MathF.Abs(cosine)),
                centre.Y + halfHeight * MathF.Sign(sine) * MathF.Sqrt(MathF.Abs(sine)),
                0f));
        }

        return path;
    }

    private static IEnumerable<IReadOnlyList<Vector3>> BuildEyes(float tilt)
    {
        const float halfLength = 0.065f;
        var rise = MathF.Tan(tilt) * halfLength;
        const float y = 1.15f;
        return
        [
            new[]
            {
                new Vector3(-0.145f - halfLength, y + rise, 0.02f),
                new Vector3(-0.145f + halfLength, y - rise, 0.02f)
            },
            new[]
            {
                new Vector3(0.145f - halfLength, y - rise, 0.02f),
                new Vector3(0.145f + halfLength, y + rise, 0.02f)
            }
        ];
    }

    private static IReadOnlyList<Vector3> BuildBezier(
        Vector3 start,
        Vector3 control,
        Vector3 end,
        int segments)
    {
        var path = new List<Vector3>(segments + 1);
        for (var index = 0; index <= segments; index++)
        {
            var amount = index / (float)segments;
            var inverse = 1f - amount;
            path.Add(inverse * inverse * start + 2f * inverse * amount * control + amount * amount * end);
        }

        return path;
    }

    private static IReadOnlyList<Vector3> BuildEllipseArc(
        Vector2 centre,
        float radiusX,
        float radiusY,
        float startAngle,
        float endAngle,
        int segments)
    {
        var path = new List<Vector3>(segments + 1);
        for (var index = 0; index <= segments; index++)
        {
            var amount = index / (float)segments;
            var angle = MathHelper.Lerp(startAngle, endAngle, amount);
            path.Add(new Vector3(
                centre.X + MathF.Cos(angle) * radiusX,
                centre.Y + MathF.Sin(angle) * radiusY,
                0f));
        }

        return path;
    }

    private static float ComputeBlinkScale(double elapsedMilliseconds)
    {
        var nextBlink = 3000.0;
        var blinkCount = 0;
        while (elapsedMilliseconds >= nextBlink + 600.0)
        {
            blinkCount++;
            var noise = Math.Sin(17.0 + blinkCount * 78.233) * 43758.5453;
            var fraction = noise - Math.Floor(noise);
            nextBlink += 5200.0 + fraction * 2400.0;
        }

        if (elapsedMilliseconds < nextBlink)
        {
            return 1f;
        }

        var phase = Math.Clamp((elapsedMilliseconds - nextBlink) / 600.0, 0.0, 1.0);
        var envelope = Math.Pow(Math.Sin(Math.PI * phase), 1.5);
        return 1f - 0.85f * (float)envelope;
    }

    private void DrawGlowRibbon(
        IReadOnlyList<Vector3> path,
        float halfWidth,
        Color colour,
        float haloScale = 4f,
        float haloAlphaScale = 0.22f)
    {
        if (path.Count < 2)
        {
            return;
        }

        ConfigureColorEffect(Matrix.Identity);
        _graphicsDevice.BlendState = BlendState.Additive;
        DrawRibbon(path, halfWidth * haloScale, MultiplyAlpha(colour, haloAlphaScale));

        _graphicsDevice.BlendState = BlendState.AlphaBlend;
        DrawRibbon(path, halfWidth, colour);
    }

    private void DrawRibbon(IReadOnlyList<Vector3> path, float halfWidth, Color colour)
    {
        var leftStrip = new VertexPositionColor[path.Count * 2];
        var rightStrip = new VertexPositionColor[path.Count * 2];
        var edge = MultiplyAlpha(colour, 0.35f);

        for (var index = 0; index < path.Count; index++)
        {
            var direction = index switch
            {
                0 => path[1] - path[0],
                var last when last == path.Count - 1 => path[^1] - path[^2],
                _ => path[index + 1] - path[index - 1]
            };
            var length = MathF.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
            var normal = length < 0.00001f
                ? Vector3.UnitY
                : new Vector3(-direction.Y / length, direction.X / length, 0f);
            var centre = path[index];
            var left = centre + normal * halfWidth;
            var right = centre - normal * halfWidth;

            leftStrip[index * 2] = new VertexPositionColor(left, edge);
            leftStrip[index * 2 + 1] = new VertexPositionColor(centre, colour);
            rightStrip[index * 2] = new VertexPositionColor(centre, colour);
            rightStrip[index * 2 + 1] = new VertexPositionColor(right, edge);
        }

        DrawTriangleStrip(leftStrip, leftStrip.Length - 2);
        DrawTriangleStrip(rightStrip, rightStrip.Length - 2);
    }

    private void DrawTexturedPlane(
        Texture2D texture,
        Vector3 centre,
        float width,
        float height,
        Color tint,
        BlendState blendState)
    {
        var halfWidth = width / 2f;
        var halfHeight = height / 2f;
        var vertices = new[]
        {
            new VertexPositionColorTexture(centre + new Vector3(-halfWidth, halfHeight, 0f), tint, new Vector2(0f, 0f)),
            new VertexPositionColorTexture(centre + new Vector3(halfWidth, halfHeight, 0f), tint, new Vector2(1f, 0f)),
            new VertexPositionColorTexture(centre + new Vector3(-halfWidth, -halfHeight, 0f), tint, new Vector2(0f, 1f)),
            new VertexPositionColorTexture(centre + new Vector3(halfWidth, -halfHeight, 0f), tint, new Vector2(1f, 1f))
        };

        DrawTexturedTriangles(texture, vertices, blendState);
    }

    private void DrawLightColumn(
        Vector3 topLeft,
        Vector3 topRight,
        Vector3 bottomLeft,
        Vector3 bottomRight,
        Color tint)
    {
        var vertices = new[]
        {
            new VertexPositionColorTexture(topLeft, tint, new Vector2(0f, 0f)),
            new VertexPositionColorTexture(topRight, tint, new Vector2(1f, 0f)),
            new VertexPositionColorTexture(bottomLeft, tint, new Vector2(0f, 1f)),
            new VertexPositionColorTexture(bottomRight, tint, new Vector2(1f, 1f))
        };

        DrawTexturedTriangles(_verticalFade, vertices, BlendState.Additive);
    }

    private void DrawTexturedTriangles(
        Texture2D texture,
        VertexPositionColorTexture[] vertices,
        BlendState blendState)
    {
        _graphicsDevice.BlendState = blendState;
        _effect.World = Matrix.Identity;
        _effect.View = _view;
        _effect.Projection = _projection;
        _effect.VertexColorEnabled = true;
        _effect.TextureEnabled = true;
        _effect.Texture = texture;

        foreach (var pass in _effect.CurrentTechnique.Passes)
        {
            pass.Apply();
            _graphicsDevice.DrawUserPrimitives(PrimitiveType.TriangleStrip, vertices, 0, 2);
        }
    }

    private static Color MultiplyAlpha(Color colour, float multiplier) =>
        new(colour.R, colour.G, colour.B, (byte)Math.Clamp((int)(colour.A * multiplier), 0, 255));

    private static Texture2D BuildRadialGlow(GraphicsDevice graphicsDevice)
    {
        const int size = 64;
        var data = new Color[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var normalX = (x + 0.5f) / size - 0.5f;
                var normalY = (y + 0.5f) / size - 0.5f;
                var radius = Math.Clamp(MathF.Sqrt(normalX * normalX + normalY * normalY) / 0.5f, 0f, 1f);
                var alpha = MathF.Pow(Math.Max(0f, 1f - radius * radius), 1.5f);
                data[y * size + x] = new Color((byte)255, (byte)255, (byte)255, (byte)(alpha * 255f));
            }
        }

        var texture = new Texture2D(graphicsDevice, size, size, mipmap: false, SurfaceFormat.Color);
        texture.SetData(data);
        return texture;
    }

    private static Texture2D BuildVerticalFade(GraphicsDevice graphicsDevice)
    {
        const int height = 32;
        var data = new Color[height];
        for (var y = 0; y < height; y++)
        {
            var alpha = 1f - y / (float)(height - 1);
            data[y] = new Color((byte)255, (byte)255, (byte)255, (byte)(alpha * 255f));
        }

        var texture = new Texture2D(graphicsDevice, 1, height, mipmap: false, SurfaceFormat.Color);
        texture.SetData(data);
        return texture;
    }

    private void DrawPanelGlow(ScenePanel panel)
    {
        var color = new Color(25, 171, 224, 38);
        var vertices = QuadColor(panel.Width + 0.28f, panel.Height + 0.28f, new Vector3(0f, 0f, -0.04f), color);
        ConfigureColorEffect(panel.World);
        DrawTriangleStrip(vertices, 2);
    }

    private void DrawPanel(ScenePanel panel)
    {
        var texture = panel.Texture;
        if (texture == null)
        {
            AutomatonDebug.LogWarning($"SpatialSceneRenderer.DrawPanel: {panel.Name} has no texture");
            return;
        }

        var halfWidth = panel.Width / 2f;
        var halfHeight = panel.Height / 2f;
        var vertices = new[]
        {
            new VertexPositionColorTexture(new Vector3(-halfWidth, halfHeight, 0f), Color.White, new Vector2(0f, 0f)),
            new VertexPositionColorTexture(new Vector3(halfWidth, halfHeight, 0f), Color.White, new Vector2(1f, 0f)),
            new VertexPositionColorTexture(new Vector3(-halfWidth, -halfHeight, 0f), Color.White, new Vector2(0f, 1f)),
            new VertexPositionColorTexture(new Vector3(halfWidth, -halfHeight, 0f), Color.White, new Vector2(1f, 1f))
        };

        _effect.World = panel.World;
        _effect.View = _view;
        _effect.Projection = _projection;
        _effect.VertexColorEnabled = true;
        _effect.TextureEnabled = true;
        _effect.Texture = texture;

        foreach (var pass in _effect.CurrentTechnique.Passes)
        {
            pass.Apply();
            _graphicsDevice.DrawUserPrimitives(PrimitiveType.TriangleStrip, vertices, 0, 2);
        }
    }

    private void DrawPanelFrame(ScenePanel panel, double elapsedMilliseconds)
    {
        var lines = new List<VertexPositionColor>();
        var halfWidth = panel.Width / 2f;
        var halfHeight = panel.Height / 2f;
        var cyan = new Color(67, 215, 255, 230);
        var violet = new Color(178, 113, 255, 210);

        // Scaled to the panel rather than fixed, so the smaller room panel does not end up
        // wearing corner brackets that meet in the middle of its edges.
        var length = Math.Min(0.34f, panel.Width * 0.09f);
        var z = 0.025f;

        AddCorner(lines, -halfWidth, halfHeight, 1f, -1f, length, z, cyan);
        AddCorner(lines, halfWidth, halfHeight, -1f, -1f, length, z, violet);
        AddCorner(lines, -halfWidth, -halfHeight, 1f, 1f, length, z, violet);
        AddCorner(lines, halfWidth, -halfHeight, -1f, 1f, length, z, cyan);

        var scan = (float)(elapsedMilliseconds % 6000.0 / 6000.0);
        var scanY = halfHeight - scan * panel.Height;
        AddLine(lines, new Vector3(-halfWidth, scanY, z), new Vector3(halfWidth, scanY, z), new Color(80, 220, 255, 42));

        ConfigureColorEffect(panel.World);
        DrawLines(lines);
    }

    private void DrawLines(List<VertexPositionColor> vertices)
    {
        if (vertices.Count == 0)
        {
            return;
        }

        foreach (var pass in _effect.CurrentTechnique.Passes)
        {
            pass.Apply();
            _graphicsDevice.DrawUserPrimitives(PrimitiveType.LineList, vertices.ToArray(), 0, vertices.Count / 2);
        }
    }

    private void DrawTriangleStrip(VertexPositionColor[] vertices, int primitiveCount)
    {
        foreach (var pass in _effect.CurrentTechnique.Passes)
        {
            pass.Apply();
            _graphicsDevice.DrawUserPrimitives(PrimitiveType.TriangleStrip, vertices, 0, primitiveCount);
        }
    }

    private static VertexPositionColor[] QuadColor(float width, float height, Vector3 offset, Color color)
    {
        var halfWidth = width / 2f;
        var halfHeight = height / 2f;
        return
        [
            new VertexPositionColor(offset + new Vector3(-halfWidth, halfHeight, 0f), color),
            new VertexPositionColor(offset + new Vector3(halfWidth, halfHeight, 0f), color),
            new VertexPositionColor(offset + new Vector3(-halfWidth, -halfHeight, 0f), color),
            new VertexPositionColor(offset + new Vector3(halfWidth, -halfHeight, 0f), color)
        ];
    }

    private static void AddLine(List<VertexPositionColor> lines, Vector3 from, Vector3 to, Color color)
    {
        lines.Add(new VertexPositionColor(from, color));
        lines.Add(new VertexPositionColor(to, color));
    }

    private static void AddEllipse(
        List<VertexPositionColor> lines,
        Vector3 centre,
        float radiusX,
        float radiusY,
        Color color,
        int segments)
    {
        for (var index = 0; index < segments; index++)
        {
            var angleA = MathHelper.TwoPi * index / segments;
            var angleB = MathHelper.TwoPi * (index + 1) / segments;
            AddLine(
                lines,
                centre + new Vector3(MathF.Cos(angleA) * radiusX, MathF.Sin(angleA) * radiusY, 0f),
                centre + new Vector3(MathF.Cos(angleB) * radiusX, MathF.Sin(angleB) * radiusY, 0f),
                color);
        }
    }

    private static void AddCorner(
        List<VertexPositionColor> lines,
        float x,
        float y,
        float directionX,
        float directionY,
        float length,
        float z,
        Color color)
    {
        var corner = new Vector3(x, y, z);
        AddLine(lines, corner, corner + new Vector3(directionX * length, 0f, 0f), color);
        AddLine(lines, corner, corner + new Vector3(0f, directionY * length, 0f), color);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _verticalFade.Dispose();
        _radialGlow.Dispose();
        _effect.Dispose();
    }
}
