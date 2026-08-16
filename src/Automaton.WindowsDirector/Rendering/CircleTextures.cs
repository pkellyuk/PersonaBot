using Automaton.Core.Services;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Automaton.WindowsDirector.Rendering;

/// <summary>
/// Round shapes, for a framework whose only primitive is a textured quad.
///
/// The Android Helper's talk button is drawn rather than themed - a blurred halo, a
/// gradient face, a swept rim - and none of that has an equivalent here. What does
/// translate is the alpha profile of each shape as a function of distance from the
/// centre, so each one is rasterised once into a square texture at startup and then drawn
/// scaled and tinted. A circle is one quad, whatever size it ends up.
///
/// Generated at high resolution and drawn smaller, so the edges stay smooth without any
/// per-frame antialiasing: a 256-pixel disc drawn at 110 is being minified, which is the
/// case bilinear filtering handles well.
///
/// Alpha is straight, not premultiplied, matching <see cref="GlyphAtlas"/> - callers draw
/// through <see cref="TextRenderer"/>, which sets the blend state accordingly.
/// </summary>
public sealed class CircleTextures : IDisposable
{
    /// <summary>
    /// Side of each generated texture. Comfortably above the largest circle drawn, which
    /// is the talk button.
    /// </summary>
    private const int TextureSize = 256;

    /// <summary>
    /// Where a shape's defining feature sits, as a fraction of the texture radius: the
    /// disc's edge, the ring's line, the halo's brightest point.
    ///
    /// The invariant that matters is that <see cref="TextRenderer.DrawCircle"/> divides by
    /// this, so a caller's radius always means "where the feature lands" whatever shape it
    /// asks for. Without that, a disc and a ring drawn at the same radius came out
    /// different sizes and the button's face spilled past its own rim.
    ///
    /// The values differ because the shapes need different amounts of room to fade out.
    /// A hard-edged disc needs almost none; the halo is a broad glow whose tail was being
    /// cut off square by the texture border, drawing a visible box around the button, so
    /// it is rasterised at less than half scale and given the rest as margin.
    /// </summary>
    public static float FeatureRadiusOf(CircleShape shape) => shape switch
    {
        CircleShape.Halo => 0.45f,
        _ => 0.88f
    };

    private bool _disposed;

    private CircleTextures(Texture2D disc, Texture2D halo, Texture2D ring, Texture2D sheen)
    {
        Disc = disc;
        Halo = halo;
        Ring = ring;
        Sheen = sheen;
    }

    /// <summary>A solid circle with a soft edge. The face, and by layering, the rim.</summary>
    public Texture2D Disc { get; }

    /// <summary>A wide, soft glow centred on the rim. What makes the button read as lit.</summary>
    public Texture2D Halo { get; }

    /// <summary>A narrow ring at the outer edge. The ripple that follows a press.</summary>
    public Texture2D Ring { get; }

    /// <summary>
    /// A soft blob fading outward from the centre, drawn offset upward over the face so
    /// the middle of the button sits back rather than reading as flat paint.
    /// </summary>
    public Texture2D Sheen { get; }

    public static CircleTextures Build(GraphicsDevice graphicsDevice)
    {
        AutomatonDebug.LogInfo("CircleTextures.Build: Entry");

        if (graphicsDevice == null)
        {
            AutomatonDebug.LogError("CircleTextures.Build: graphicsDevice is null");
            throw new ArgumentNullException(nameof(graphicsDevice));
        }

        // Each shape is the same rasteriser with a different alpha-by-radius rule, where
        // the radius passed in runs 0 at the centre to 1 at the texture edge.
        var solid = FeatureRadiusOf(CircleShape.Disc);
        var haloFeature = FeatureRadiusOf(CircleShape.Halo);

        var disc = Rasterise(graphicsDevice, radius => SmoothEdge(radius, edge: solid, softness: 0.02f));

        // A bell centred on the rim, wide enough to spill both ways so the edge looks lit
        // rather than outlined a second time. Its width is set relative to its own feature
        // radius, so the glow keeps the same proportions as every other shape.
        var halo = Rasterise(graphicsDevice, radius => Bell(radius, haloFeature, width: haloFeature * 0.19f));

        var ring = Rasterise(graphicsDevice, radius => Bell(radius, solid, width: 0.045f));

        var sheen = Rasterise(graphicsDevice, radius =>
        {
            // Strongest at the centre and gone before the rim, so it lifts the middle
            // without flattening into a second disc.
            var falloff = 1f - MathF.Min(radius / solid, 1f);
            return falloff * falloff;
        });

        AutomatonDebug.LogInfo($"CircleTextures.Build: Exit - four {TextureSize}px textures");
        return new CircleTextures(disc, halo, ring, sheen);
    }

    /// <summary>
    /// Fills a texture from a function of normalised distance to the centre. White
    /// throughout, so the alpha carries the shape and any tint applies cleanly.
    /// </summary>
    private static Texture2D Rasterise(GraphicsDevice graphicsDevice, Func<float, float> alphaAtRadius)
    {
        var pixels = new Color[TextureSize * TextureSize];
        var centre = (TextureSize - 1) / 2f;

        for (var y = 0; y < TextureSize; y++)
        {
            for (var x = 0; x < TextureSize; x++)
            {
                var dx = (x - centre) / centre;
                var dy = (y - centre) / centre;
                var radius = MathF.Sqrt(dx * dx + dy * dy);

                var alpha = Math.Clamp(alphaAtRadius(radius), 0f, 1f);
                pixels[y * TextureSize + x] = new Color((byte)255, (byte)255, (byte)255, (byte)(alpha * 255f));
            }
        }

        var texture = new Texture2D(graphicsDevice, TextureSize, TextureSize, mipmap: false, SurfaceFormat.Color);
        texture.SetData(pixels);
        return texture;
    }

    /// <summary>A gaussian peaked at <paramref name="centre"/>.</summary>
    private static float Bell(float radius, float centre, float width)
    {
        var distance = (radius - centre) / width;
        return MathF.Exp(-distance * distance);
    }

    /// <summary>Opaque inside <paramref name="edge"/>, fading to nothing across <paramref name="softness"/>.</summary>
    private static float SmoothEdge(float radius, float edge, float softness)
    {
        if (radius <= edge - softness)
        {
            return 1f;
        }

        if (radius >= edge + softness)
        {
            return 0f;
        }

        // Smoothstep, so the edge has no visible banding where it meets the background.
        var t = (radius - (edge - softness)) / (2f * softness);
        return 1f - (t * t * (3f - 2f * t));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        Disc.Dispose();
        Halo.Dispose();
        Ring.Dispose();
        Sheen.Dispose();
    }
}
