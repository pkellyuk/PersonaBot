using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Automaton.WindowsDirector.Rendering;

/// <summary>
/// Draws the Director's spatial shell and projects the existing 2D application onto a
/// movable plane. The conversation remains a normal pixel surface; only its presentation
/// and the mapping of the pointer into it are three-dimensional.
/// </summary>
public sealed class SpatialSceneRenderer : IDisposable
{
    public const int PanelPixelWidth = 1000;
    public const int PanelPixelHeight = 720;

    private const float PanelWidth = 7.8f;
    private const float PanelHeight = PanelWidth * PanelPixelHeight / PanelPixelWidth;
    private const float MinimumPanelYaw = -0.62f;
    private const float MaximumPanelYaw = 0.62f;
    private const float DragYawRadiansPerPixel = 0.0065f;
    private const float WheelYawRadiansPerNotch = 0.055f;

    private readonly GraphicsDevice _graphicsDevice;
    private readonly BasicEffect _effect;
    private Vector3 _panelPosition;
    private float _panelYaw;
    private bool _disposed;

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

        ResetPanel();
    }

    public void ResetPanel()
    {
        _panelPosition = new Vector3(-1.25f, 0.12f, 0.35f);
        _panelYaw = -0.085f;
    }

    /// <summary>Moves the panel parallel to the camera-facing composition.</summary>
    public void MovePanel(int deltaX, int deltaY, Viewport viewport)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0)
        {
            return;
        }

        var scale = 8.5f / viewport.Height;
        _panelPosition.X = Math.Clamp(_panelPosition.X + deltaX * scale, -2.4f, 1.8f);
        _panelPosition.Y = Math.Clamp(_panelPosition.Y - deltaY * scale, -1.15f, 1.25f);
    }

    /// <summary>Moves the panel toward or away from the camera.</summary>
    public void ChangePanelDepth(int wheelDelta)
    {
        _panelPosition.Z = Math.Clamp(_panelPosition.Z + wheelDelta / 120f * 0.22f, -1.7f, 2.0f);
    }

    /// <summary>Rotates the panel horizontally from a middle-button pointer drag.</summary>
    public void RotatePanelFromDrag(int deltaX)
    {
        ChangePanelYaw(deltaX * DragYawRadiansPerPixel);
    }

    /// <summary>Rotates the panel horizontally by one restrained step per wheel notch.</summary>
    public void RotatePanelFromWheel(int wheelDelta)
    {
        ChangePanelYaw(wheelDelta / 120f * WheelYawRadiansPerNotch);
    }

    private void ChangePanelYaw(float radians)
    {
        _panelYaw = Math.Clamp(_panelYaw + radians, MinimumPanelYaw, MaximumPanelYaw);
    }

    public void Draw(Texture2D panelTexture, double elapsedMilliseconds)
    {
        if (panelTexture == null)
        {
            throw new ArgumentNullException(nameof(panelTexture));
        }

        UpdateCamera(_graphicsDevice.Viewport);

        _graphicsDevice.BlendState = BlendState.AlphaBlend;
        _graphicsDevice.DepthStencilState = DepthStencilState.Default;
        _graphicsDevice.RasterizerState = RasterizerState.CullNone;
        _graphicsDevice.SamplerStates[0] = SamplerState.LinearClamp;

        DrawBackdrop(elapsedMilliseconds);
        DrawGrid(elapsedMilliseconds);
        DrawAvatar();
        DrawPanelGlow();
        DrawPanel(panelTexture);
        DrawPanelFrame(elapsedMilliseconds);
    }

    /// <summary>
    /// Intersects a screen ray with the panel and returns the corresponding pixel on the
    /// original 2D surface. This is what keeps all existing hit testing unchanged.
    /// </summary>
    public bool TryMapScreenToPanel(Point screenPoint, Viewport viewport, out Point panelPoint)
    {
        panelPoint = new Point(-1, -1);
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
        var direction = Vector3.Normalize(far - near);

        var panelWorld = PanelWorld;
        var planePoint = Vector3.Transform(Vector3.Zero, panelWorld);
        var planeNormal = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, panelWorld));
        var denominator = Vector3.Dot(direction, planeNormal);
        if (Math.Abs(denominator) < 0.0001f)
        {
            return false;
        }

        var distance = Vector3.Dot(planePoint - near, planeNormal) / denominator;
        if (distance < 0f)
        {
            return false;
        }

        var hit = near + direction * distance;
        var local = Vector3.Transform(hit, Matrix.Invert(panelWorld));
        var u = local.X / PanelWidth + 0.5f;
        var v = 0.5f - local.Y / PanelHeight;
        if (u < 0f || u > 1f || v < 0f || v > 1f)
        {
            return false;
        }

        panelPoint = new Point(
            Math.Clamp((int)(u * PanelPixelWidth), 0, PanelPixelWidth - 1),
            Math.Clamp((int)(v * PanelPixelHeight), 0, PanelPixelHeight - 1));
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

    private Matrix PanelWorld =>
        Matrix.CreateRotationY(_panelYaw) * Matrix.CreateTranslation(_panelPosition);

    private void UpdateCamera(Viewport viewport)
    {
        var aspect = Math.Max(0.5f, viewport.AspectRatio);
        _view = Matrix.CreateLookAt(
            new Vector3(0f, 0.35f, 10.2f),
            new Vector3(-0.05f, 0.05f, 0f),
            Vector3.Up);
        _projection = Matrix.CreatePerspectiveFieldOfView(
            MathHelper.ToRadians(47f),
            aspect,
            0.1f,
            60f);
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

    private void DrawAvatar()
    {
        var lines = new List<VertexPositionColor>();
        var cyan = new Color(75, 218, 255, 235);
        var violet = new Color(176, 116, 255, 210);
        var dim = new Color(76, 129, 166, 130);
        var centre = new Vector3(4.05f, -0.05f, -0.05f);

        AddEllipse(lines, centre + new Vector3(0f, 1.18f, 0f), 0.48f, 0.58f, cyan, 28);
        AddLine(lines, centre + new Vector3(-0.5f, 0.48f, 0f), centre + new Vector3(0.5f, 0.48f, 0f), violet);
        AddLine(lines, centre + new Vector3(-0.5f, 0.48f, 0f), centre + new Vector3(-0.76f, -0.38f, 0f), cyan);
        AddLine(lines, centre + new Vector3(0.5f, 0.48f, 0f), centre + new Vector3(0.76f, -0.38f, 0f), cyan);
        AddLine(lines, centre + new Vector3(-0.76f, -0.38f, 0f), centre + new Vector3(-0.52f, -1.48f, 0f), violet);
        AddLine(lines, centre + new Vector3(0.76f, -0.38f, 0f), centre + new Vector3(0.52f, -1.48f, 0f), violet);
        AddLine(lines, centre + new Vector3(-0.52f, -1.48f, 0f), centre + new Vector3(0.52f, -1.48f, 0f), cyan);
        AddLine(lines, centre + new Vector3(0f, 0.48f, 0f), centre + new Vector3(0f, -1.48f, 0f), dim);
        AddEllipse(lines, centre + new Vector3(0f, -1.62f, 0f), 1.02f, 0.22f, dim, 32);
        AddEllipse(lines, centre + new Vector3(0f, -1.62f, 0f), 0.72f, 0.14f, violet, 32);

        // Face and chest registration marks make the placeholder clearly intentional.
        AddLine(lines, centre + new Vector3(-0.2f, 1.22f, 0.02f), centre + new Vector3(0.2f, 1.22f, 0.02f), dim);
        AddLine(lines, centre + new Vector3(0f, 0.02f, 0.02f), centre + new Vector3(0f, -0.28f, 0.02f), violet);
        AddLine(lines, centre + new Vector3(-0.15f, -0.13f, 0.02f), centre + new Vector3(0.15f, -0.13f, 0.02f), violet);

        ConfigureColorEffect(Matrix.Identity);
        DrawLines(lines);
    }

    private void DrawPanelGlow()
    {
        var color = new Color(25, 171, 224, 38);
        var width = PanelWidth + 0.28f;
        var height = PanelHeight + 0.28f;
        var vertices = QuadColor(width, height, new Vector3(0f, 0f, -0.04f), color);
        ConfigureColorEffect(PanelWorld);
        DrawTriangleStrip(vertices, 2);
    }

    private void DrawPanel(Texture2D panelTexture)
    {
        var halfWidth = PanelWidth / 2f;
        var halfHeight = PanelHeight / 2f;
        var vertices = new[]
        {
            new VertexPositionColorTexture(new Vector3(-halfWidth, halfHeight, 0f), Color.White, new Vector2(0f, 0f)),
            new VertexPositionColorTexture(new Vector3(halfWidth, halfHeight, 0f), Color.White, new Vector2(1f, 0f)),
            new VertexPositionColorTexture(new Vector3(-halfWidth, -halfHeight, 0f), Color.White, new Vector2(0f, 1f)),
            new VertexPositionColorTexture(new Vector3(halfWidth, -halfHeight, 0f), Color.White, new Vector2(1f, 1f))
        };

        _effect.World = PanelWorld;
        _effect.View = _view;
        _effect.Projection = _projection;
        _effect.VertexColorEnabled = true;
        _effect.TextureEnabled = true;
        _effect.Texture = panelTexture;

        foreach (var pass in _effect.CurrentTechnique.Passes)
        {
            pass.Apply();
            _graphicsDevice.DrawUserPrimitives(PrimitiveType.TriangleStrip, vertices, 0, 2);
        }
    }

    private void DrawPanelFrame(double elapsedMilliseconds)
    {
        var lines = new List<VertexPositionColor>();
        var halfWidth = PanelWidth / 2f;
        var halfHeight = PanelHeight / 2f;
        var cyan = new Color(67, 215, 255, 230);
        var violet = new Color(178, 113, 255, 210);
        var length = 0.34f;
        var z = 0.025f;

        AddCorner(lines, -halfWidth, halfHeight, 1f, -1f, length, z, cyan);
        AddCorner(lines, halfWidth, halfHeight, -1f, -1f, length, z, violet);
        AddCorner(lines, -halfWidth, -halfHeight, 1f, 1f, length, z, violet);
        AddCorner(lines, halfWidth, -halfHeight, -1f, 1f, length, z, cyan);

        var scan = (float)(elapsedMilliseconds % 6000.0 / 6000.0);
        var scanY = halfHeight - scan * PanelHeight;
        AddLine(lines, new Vector3(-halfWidth, scanY, z), new Vector3(halfWidth, scanY, z), new Color(80, 220, 255, 42));

        ConfigureColorEffect(PanelWorld);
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
        _effect.Dispose();
    }
}
