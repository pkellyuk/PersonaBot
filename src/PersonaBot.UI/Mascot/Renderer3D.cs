using System.Numerics;
using SkiaSharp;

namespace PersonaBot.Mascot;

/// <summary>
/// Draws a model with Skia: each vertex is lit as the website's scene lights the bot (a sky/ground hemisphere light, a
/// white key light from the upper left, a violet rim light from behind, glossy clear-coat highlights, ACES tone mapping),
/// triangles facing away are dropped, the rest drawn back to front with their vertex colours, and glowing parts drawn
/// again blurred on top for bloom. Small models (a few thousand triangles) render comfortably every frame on the CPU.
/// </summary>
public sealed class Renderer3D
{
    public Vector3 CameraPosition { get; set; } = new(0, 1.4f, 6.5f);
    public Vector3 CameraTarget { get; set; } = new(0, 1.2f, 0);
    public float FieldOfViewDegrees { get; set; } = 34;

    // bot.html: HemisphereLight(0xbcc8ff, 0x1a1030, 0.9); key DirectionalLight(white, 1.15) at (-4, 6, 6);
    // rim DirectionalLight(0x9b7bfa, 1.2) at (3, 3, -5); exposure 1.1.
    private static readonly Vector3 Sky = Linear(0xBCC8FF);
    private static readonly Vector3 Ground = Linear(0x1A1030);
    private static readonly Vector3 KeyDirection = Vector3.Normalize(new Vector3(-4, 6, 6));
    private static readonly Vector3 RimDirection = Vector3.Normalize(new Vector3(3, 3, -5));
    private static readonly Vector3 RimColor = Linear(0x9B7BFA);
    private const float Exposure = 1.1f;

    private readonly List<Triangle> _triangles = [];

    private readonly record struct Triangle(SKPoint A, SKPoint B, SKPoint C, SKColor CA, SKColor CB, SKColor CC, float Depth, bool Glows);

    /// <summary>
    /// Draws <paramref name="root"/>, placed in the world by <paramref name="world"/>, onto <paramref name="canvas"/> of
    /// <paramref name="width"/> × <paramref name="height"/> pixels. Returns the number of triangles drawn.
    /// </summary>
    public int Render(SKCanvas canvas, int width, int height, Node3D root, Matrix4x4 world, float glow = 1)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(root);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        var view = Matrix4x4.CreateLookAt(CameraPosition, CameraTarget, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(FieldOfViewDegrees * MathF.PI / 180, width / (float)height, 0.05f, 100);
        var viewProjection = view * projection;
        _triangles.Clear();
        root.Walk(world, (node, transform) =>
        {
            if (node.Mesh is not { } mesh || node.Material is not { } material) return;
            Collect(mesh, material, transform, view, viewProjection, width, height);
        });
        // Back to front.
        _triangles.Sort((a, b) => b.Depth.CompareTo(a.Depth));
        Draw(canvas, _triangles, glowOnly: false);
        if (glow > 0 && _triangles.Exists(t => t.Glows))
        {
            // Bloom: the glowing parts blurred and added on top. Every other part is drawn black in its place in the
            // depth order, so a part in front hides the glow of one behind it (the flames behind the body).
            using var blur = SKImageFilter.CreateBlur(width / 90f * glow, width / 90f * glow);
            using var paint = new SKPaint { ImageFilter = blur, BlendMode = SKBlendMode.Plus };
            canvas.SaveLayer(paint);
            Draw(canvas, _triangles, glowOnly: true);
            canvas.Restore();
        }
        return _triangles.Count;
    }

    private void Collect(Mesh3D mesh, Material3D material, Matrix4x4 transform, Matrix4x4 view, Matrix4x4 viewProjection, int width, int height)
    {
        var count = mesh.Positions.Length;
        var screen = new SKPoint[count];
        var depth = new float[count];
        var colours = new SKColor[count];
        var worldNormals = new Vector3[count];
        var normalMatrix = Matrix4x4.Invert(transform, out var inverse) ? Matrix4x4.Transpose(inverse) : transform;
        var albedo = Linear(material.Color);
        var alpha = (byte)Math.Clamp(material.Opacity * 255, 0, 255);
        for (var i = 0; i < count; i++)
        {
            var p = Vector3.Transform(mesh.Positions[i], transform);
            var n = Vector3.TransformNormal(mesh.Normals[i], normalMatrix);
            n = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitZ;
            worldNormals[i] = n;
            var clip = Vector4.Transform(new Vector4(p, 1), viewProjection);
            var w = MathF.Abs(clip.W) < 1e-6f ? 1e-6f : clip.W;
            screen[i] = new SKPoint((clip.X / w * 0.5f + 0.5f) * width, (0.5f - clip.Y / w * 0.5f) * height);
            depth[i] = -Vector3.Transform(p, view).Z;
            colours[i] = Shade(albedo, material, n, Vector3.Normalize(CameraPosition - p), alpha);
        }
        var cameraForward = Vector3.Normalize(CameraTarget - CameraPosition);
        var glows = material.Emissive >= 0.5f;
        var indices = mesh.Indices;
        for (var t = 0; t < indices.Length; t += 3)
        {
            int a = indices[t], b = indices[t + 1], c = indices[t + 2];
            // Facing away (by the normals, not the winding): hidden behind the part's own front.
            var facing = worldNormals[a] + worldNormals[b] + worldNormals[c];
            var centre = (Vector3.Transform(mesh.Positions[a], transform) + Vector3.Transform(mesh.Positions[b], transform) + Vector3.Transform(mesh.Positions[c], transform)) / 3;
            if (Vector3.Dot(facing, CameraPosition - centre) <= 0) continue;
            _triangles.Add(new Triangle(screen[a], screen[b], screen[c], colours[a], colours[b], colours[c], (depth[a] + depth[b] + depth[c]) / 3 - material.DepthBias, glows));
        }
    }

    /// <summary>Draws the triangles in order; for the glow pass, the parts that don't glow in opaque black.</summary>
    private static void Draw(SKCanvas canvas, List<Triangle> triangles, bool glowOnly)
    {
        if (triangles.Count == 0) return;
        var points = new SKPoint[triangles.Count * 3];
        var colours = new SKColor[triangles.Count * 3];
        for (var i = 0; i < triangles.Count; i++)
        {
            var t = triangles[i];
            points[i * 3] = t.A; points[i * 3 + 1] = t.B; points[i * 3 + 2] = t.C;
            if (glowOnly && !t.Glows)
            {
                colours[i * 3] = colours[i * 3 + 1] = colours[i * 3 + 2] = SKColors.Black;
                continue;
            }
            colours[i * 3] = t.CA; colours[i * 3 + 1] = t.CB; colours[i * 3 + 2] = t.CC;
        }
        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };
        using var vertices = SKVertices.CreateCopy(SKVertexMode.Triangles, points, null, colours);
        canvas.DrawVertices(vertices, SKBlendMode.Modulate, paint);
    }

    /// <summary>One vertex's colour under the scene's lights.</summary>
    private static SKColor Shade(Vector3 albedo, Material3D material, Vector3 normal, Vector3 toCamera, byte alpha)
    {
        Vector3 colour;
        if (material.Unlit)
        {
            colour = albedo;
        }
        else
        {
            var hemi = Vector3.Lerp(Ground, Sky, normal.Y * 0.5f + 0.5f) * 0.9f;
            var key = MathF.Max(0, Vector3.Dot(normal, KeyDirection)) * 1.15f;
            var rim = MathF.Max(0, Vector3.Dot(normal, RimDirection)) * 1.2f;
            colour = albedo * (hemi * 1.25f + new Vector3(key * 1.3f) + RimColor * rim);
            // Glossy clear coat: a tight highlight from each light, stronger the smoother the surface.
            var shininess = 8 + (1 - material.Roughness) * 120;
            var keyHalf = Vector3.Normalize(KeyDirection + toCamera);
            var rimHalf = Vector3.Normalize(RimDirection + toCamera);
            var spec = MathF.Pow(MathF.Max(0, Vector3.Dot(normal, keyHalf)), shininess) * 1.15f
                       + MathF.Pow(MathF.Max(0, Vector3.Dot(normal, rimHalf)), shininess) * 0.6f;
            // Clear coat reflects more at grazing angles (Fresnel).
            var fresnel = 0.04f + 0.96f * MathF.Pow(1 - MathF.Max(0, Vector3.Dot(normal, toCamera)), 5);
            colour += new Vector3(spec * material.Gloss) + Sky * (fresnel * material.Gloss * 0.25f);
            colour += albedo * material.Emissive;
        }
        colour *= Exposure;
        return new SKColor(ToSrgb(Aces(colour.X)), ToSrgb(Aces(colour.Y)), ToSrgb(Aces(colour.Z)), alpha);
    }

    /// <summary>ACES filmic tone mapping (Narkowicz's fit), as three.js's ACESFilmicToneMapping approximates.</summary>
    private static float Aces(float x)
    {
        x *= 0.6f;
        return Math.Clamp(x * (2.51f * x + 0.03f) / (x * (2.43f * x + 0.59f) + 0.14f), 0, 1);
    }

    private static byte ToSrgb(float linear)
    {
        var s = linear <= 0.0031308f ? linear * 12.92f : 1.055f * MathF.Pow(linear, 1 / 2.4f) - 0.055f;
        return (byte)Math.Clamp(MathF.Round(s * 255), 0, 255);
    }

    /// <summary>An sRGB hex colour (as three.js takes it) in linear light.</summary>
    public static Vector3 Linear(uint hex)
    {
        static float Channel(uint v)
        {
            var c = v / 255f;
            return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }
        return new Vector3(Channel(hex >> 16 & 0xFF), Channel(hex >> 8 & 0xFF), Channel(hex & 0xFF));
    }
}
