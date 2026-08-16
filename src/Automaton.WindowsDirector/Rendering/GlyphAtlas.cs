using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Automaton.Core.Services;
using Microsoft.Xna.Framework.Graphics;
using XnaColor = Microsoft.Xna.Framework.Color;
using XnaRectangle = Microsoft.Xna.Framework.Rectangle;
using XnaVector2 = Microsoft.Xna.Framework.Vector2;

namespace Automaton.WindowsDirector.Rendering;

/// <summary>
/// Text, for a framework that has none.
///
/// MonoGame draws textured quads and nothing else: no fonts, no measuring, no wrapping.
/// The conventional answer is the MGCB content pipeline baking a SpriteFont, which means
/// a build step and a glyph set fixed at build time. This does it at startup instead -
/// GDI+ rasterises every glyph we need into one bitmap, which is uploaded as a single
/// <see cref="Texture2D"/> and drawn as source rectangles out of it.
///
/// That choice is only available because this client is Windows-only, which it is: it
/// uses the in-box Windows recognizer and WASAPI/WinMM audio regardless. In exchange
/// there is no content build, and any installed Windows font can be used.
///
/// Coverage is stored as straight (non-premultiplied) alpha over white, so a glyph can be
/// tinted with an ordinary colour. Callers must therefore draw with
/// <see cref="BlendState.NonPremultiplied"/>; <see cref="TextRenderer"/> does.
/// </summary>
public sealed class GlyphAtlas : IDisposable
{
    /// <summary>
    /// Printable ASCII, plus the handful of typographic characters the shared Director
    /// strings actually contain - the ellipsis in "Sending in 2.5s…", the separator in
    /// "Armed · pause", the em dash in "Not attached — will not send.", the marker in
    /// "Auto ▸ on", and the curly quotes around a wake phrase. A glyph that is missing
    /// from the atlas draws as nothing, so this list is not cosmetic.
    /// </summary>
    private const string ExtraCharacters = "…·▸—–“”‘’•✓×→";

    private const char FirstAscii = ' ';
    private const char LastAscii = '~';

    /// <summary>Keeps bilinear sampling from bleeding a neighbouring glyph into the edge of this one.</summary>
    private const int GlyphPaddingPixels = 2;

    private readonly Dictionary<char, Glyph> _glyphs = new();
    private readonly Texture2D _texture;
    private readonly float _lineHeight;
    private readonly Glyph _fallback;
    private bool _disposed;

    private GlyphAtlas(Texture2D texture, Dictionary<char, Glyph> glyphs, float lineHeight, Glyph fallback)
    {
        _texture = texture;
        _glyphs = glyphs;
        _lineHeight = lineHeight;
        _fallback = fallback;
    }

    /// <summary>The texture every glyph is drawn from.</summary>
    public Texture2D Texture => _texture;

    /// <summary>Distance between the tops of two consecutive lines.</summary>
    public float LineHeight => _lineHeight;

    /// <summary>
    /// Rasterises a font at one size.
    ///
    /// <paramref name="fontFamily"/> is looked up by name and quietly falls back to the
    /// system's default sans-serif when it is not installed - a missing font is a reason
    /// to look slightly different, not a reason to fail to start.
    /// </summary>
    public static GlyphAtlas Build(GraphicsDevice graphicsDevice, string fontFamily, float sizeInPoints, bool bold = false)
    {
        AutomatonDebug.LogInfo($"GlyphAtlas.Build: Entry - family={fontFamily}, size={sizeInPoints}, bold={bold}");

        if (graphicsDevice == null)
        {
            AutomatonDebug.LogError("GlyphAtlas.Build: graphicsDevice is null");
            throw new ArgumentNullException(nameof(graphicsDevice));
        }

        if (sizeInPoints <= 0)
        {
            AutomatonDebug.LogError($"GlyphAtlas.Build: sizeInPoints must be positive, got {sizeInPoints}");
            throw new ArgumentOutOfRangeException(nameof(sizeInPoints));
        }

        using var font = CreateFont(fontFamily, sizeInPoints, bold);
        var characters = BuildCharacterSet();

        // GDI+ needs a Graphics to measure against before anything can be laid out, and
        // a 1x1 surface is enough for measuring.
        using var measuringSurface = new Bitmap(1, 1);
        using var measuringGraphics = Graphics.FromImage(measuringSurface);
        ConfigureForText(measuringGraphics);

        var measured = MeasureGlyphs(measuringGraphics, font, characters);
        var lineHeight = font.GetHeight(measuringGraphics);

        var (atlasWidth, atlasHeight) = PlanAtlas(measured, lineHeight);
        var glyphs = new Dictionary<char, Glyph>(measured.Count);

        using var atlasBitmap = new Bitmap(atlasWidth, atlasHeight, PixelFormat.Format32bppArgb);
        using (var atlasGraphics = Graphics.FromImage(atlasBitmap))
        {
            atlasGraphics.Clear(Color.Transparent);
            ConfigureForText(atlasGraphics);
            DrawGlyphs(atlasGraphics, font, measured, glyphs, atlasWidth, lineHeight);
        }

        var texture = UploadAsStraightAlpha(graphicsDevice, atlasBitmap);

        // Every string that reaches a renderer is ultimately user- or network-supplied,
        // so an unmapped character must draw as something rather than silently vanish.
        var fallback = glyphs.TryGetValue('?', out var question)
            ? question
            : glyphs.Values.First();

        AutomatonDebug.LogInfo(
            $"GlyphAtlas.Build: Exit - {glyphs.Count} glyph(s), atlas={atlasWidth}x{atlasHeight}, lineHeight={lineHeight:0.0}");
        return new GlyphAtlas(texture, glyphs, lineHeight, fallback);
    }

    /// <summary>The width one line of text will occupy. Newlines are not interpreted here.</summary>
    public float MeasureWidth(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        var width = 0f;
        foreach (var character in text)
        {
            width += Resolve(character).Advance;
        }

        return width;
    }

    /// <summary>The source rectangle and metrics for one character.</summary>
    public Glyph Resolve(char character)
    {
        return _glyphs.TryGetValue(character, out var glyph) ? glyph : _fallback;
    }

    /// <summary>
    /// Draws one line at <paramref name="position"/>, which is its top-left corner.
    /// Returns the width drawn.
    /// </summary>
    public float Draw(SpriteBatch spriteBatch, string? text, XnaVector2 position, XnaColor color)
    {
        if (spriteBatch == null)
        {
            AutomatonDebug.LogError("GlyphAtlas.Draw: spriteBatch is null");
            return 0f;
        }

        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        var penX = position.X;
        foreach (var character in text)
        {
            var glyph = Resolve(character);

            // A space has an advance and no pixels; drawing its empty rectangle is a
            // wasted quad per space, and there are a lot of spaces in a transcript.
            if (glyph.Source.Width > 0 && glyph.Source.Height > 0)
            {
                spriteBatch.Draw(
                    _texture,
                    new XnaVector2(penX + glyph.BearingX, position.Y),
                    glyph.Source,
                    color);
            }

            penX += glyph.Advance;
        }

        return penX - position.X;
    }

    private static Font CreateFont(string fontFamily, float sizeInPoints, bool bold)
    {
        var style = bold ? System.Drawing.FontStyle.Bold : System.Drawing.FontStyle.Regular;

        if (string.IsNullOrWhiteSpace(fontFamily))
        {
            AutomatonDebug.LogWarning("GlyphAtlas.CreateFont: no family named, using the generic sans-serif");
            return new Font(FontFamily.GenericSansSerif, sizeInPoints, style, GraphicsUnit.Point);
        }

        try
        {
            var family = new FontFamily(fontFamily);
            return new Font(family, sizeInPoints, style, GraphicsUnit.Point);
        }
        catch (ArgumentException)
        {
            // FontFamily throws rather than returning null for a name that is not installed.
            AutomatonDebug.LogWarning($"GlyphAtlas.CreateFont: '{fontFamily}' is not installed, using the generic sans-serif");
            return new Font(FontFamily.GenericSansSerif, sizeInPoints, style, GraphicsUnit.Point);
        }
    }

    private static void ConfigureForText(Graphics graphics)
    {
        // Grid-fitted greyscale antialiasing. ClearType is deliberately not used: it
        // produces subpixel colour fringing that is correct only against the background
        // it was rendered on, and these glyphs are tinted and composited over several.
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
    }

    private static List<char> BuildCharacterSet()
    {
        var characters = new List<char>();
        for (var character = FirstAscii; character <= LastAscii; character++)
        {
            characters.Add(character);
        }

        foreach (var character in ExtraCharacters)
        {
            if (!characters.Contains(character))
            {
                characters.Add(character);
            }
        }

        return characters;
    }

    private static List<MeasuredGlyph> MeasureGlyphs(Graphics graphics, Font font, List<char> characters)
    {
        var measured = new List<MeasuredGlyph>(characters.Count);

        // The advance of a glyph is not its ink width, and GenericTypographic reports the
        // ink. For most letters the difference is a fraction of a pixel, but for a space
        // the ink is nothing at all and it reports zero - which ran every word in a
        // sentence together. Measuring the character between two bars and subtracting the
        // bars gives the true advance for every character, space included.
        var barsWidth = graphics.MeasureString("||", font, PointF.Empty, StringFormat.GenericTypographic).Width;

        foreach (var character in characters)
        {
            var text = character.ToString();

            var inkWidth = graphics.MeasureString(text, font, PointF.Empty, StringFormat.GenericTypographic).Width;
            var pairWidth = graphics.MeasureString($"|{text}|", font, PointF.Empty, StringFormat.GenericTypographic).Width;

            var advance = pairWidth - barsWidth;
            if (advance <= 0f)
            {
                // A character the font has no advance for at all. Falling back to the ink
                // width keeps the pen moving; a zero advance would stack glyphs.
                advance = inkWidth;
            }

            // One pixel of slack on the source rectangle, because the ink measurement is
            // rounded and a glyph that overhangs it is clipped down its right edge.
            measured.Add(new MeasuredGlyph(character, (float)Math.Ceiling(inkWidth) + 1f, advance));
        }

        return measured;
    }

    /// <summary>
    /// Chooses an atlas big enough for every glyph laid out in rows, rounded up to a
    /// power of two. Not a tight packer - a few hundred glyphs at UI sizes fits in about
    /// a megabyte either way, and a shelf layout is far easier to be sure is correct.
    /// </summary>
    private static (int Width, int Height) PlanAtlas(List<MeasuredGlyph> measured, float lineHeight)
    {
        const int MaximumWidth = 1024;

        var cellHeight = (int)Math.Ceiling(lineHeight) + GlyphPaddingPixels;
        var penX = 0;
        var rows = 1;

        foreach (var glyph in measured)
        {
            var cellWidth = (int)glyph.PixelWidth + GlyphPaddingPixels;
            if (penX + cellWidth > MaximumWidth)
            {
                rows++;
                penX = 0;
            }

            penX += cellWidth;
        }

        return (MaximumWidth, RoundUpToPowerOfTwo(rows * cellHeight));
    }

    private static void DrawGlyphs(
        Graphics graphics,
        Font font,
        List<MeasuredGlyph> measured,
        Dictionary<char, Glyph> glyphs,
        int atlasWidth,
        float lineHeight)
    {
        using var brush = new SolidBrush(Color.White);

        var cellHeight = (int)Math.Ceiling(lineHeight) + GlyphPaddingPixels;
        var penX = 0;
        var penY = 0;

        foreach (var glyph in measured)
        {
            var cellWidth = (int)glyph.PixelWidth + GlyphPaddingPixels;
            if (penX + cellWidth > atlasWidth)
            {
                penX = 0;
                penY += cellHeight;
            }

            if (glyph.PixelWidth > 0)
            {
                graphics.DrawString(
                    glyph.Character.ToString(),
                    font,
                    brush,
                    new PointF(penX, penY),
                    StringFormat.GenericTypographic);
            }

            glyphs[glyph.Character] = new Glyph(
                new XnaRectangle(penX, penY, (int)glyph.PixelWidth, (int)Math.Ceiling(lineHeight)),
                glyph.Advance,
                BearingX: 0f);

            penX += cellWidth;
        }
    }

    /// <summary>
    /// Turns the GDI+ surface into a texture whose RGB is white and whose alpha is the
    /// glyph's coverage, so a caller can tint it any colour.
    /// </summary>
    private static Texture2D UploadAsStraightAlpha(GraphicsDevice graphicsDevice, Bitmap bitmap)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;

        var locked = bitmap.LockBits(
            new Rectangle(0, 0, width, height),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);

        var pixels = new XnaColor[width * height];
        try
        {
            var bytes = new byte[Math.Abs(locked.Stride) * height];
            System.Runtime.InteropServices.Marshal.Copy(locked.Scan0, bytes, 0, bytes.Length);

            for (var y = 0; y < height; y++)
            {
                var rowStart = y * locked.Stride;
                for (var x = 0; x < width; x++)
                {
                    // GDI+ 32bppArgb is BGRA in memory. The glyph was drawn white, so any
                    // of the colour channels is the coverage; alpha carries it too.
                    var index = rowStart + x * 4;
                    var alpha = bytes[index + 3];
                    pixels[y * width + x] = new XnaColor((byte)255, (byte)255, (byte)255, alpha);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(locked);
        }

        var texture = new Texture2D(graphicsDevice, width, height, mipmap: false, SurfaceFormat.Color);
        texture.SetData(pixels);
        return texture;
    }

    private static int RoundUpToPowerOfTwo(int value)
    {
        var result = 1;
        while (result < value)
        {
            result <<= 1;
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _texture.Dispose();
        _glyphs.Clear();
    }

    /// <summary>Where one character lives in the atlas, and how far the pen moves after it.</summary>
    public readonly record struct Glyph(XnaRectangle Source, float Advance, float BearingX);

    private readonly record struct MeasuredGlyph(char Character, float PixelWidth, float Advance);
}
