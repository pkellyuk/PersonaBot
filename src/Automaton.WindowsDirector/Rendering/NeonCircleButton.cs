using Microsoft.Xna.Framework;

namespace Automaton.WindowsDirector.Rendering;

/// <summary>
/// A round, drawn button: halo, face, rim, caption.
///
/// The Windows counterpart of the Android Helper's <c>NeonTalkButton</c>. Same layering
/// and the same reason for it - a themed rectangle cannot do a lit rim or a breathing
/// halo - rebuilt out of the four radial textures in <see cref="CircleTextures"/> rather
/// than out of Android paints and shaders.
///
/// It draws and hit-tests, and decides nothing. Whether a press starts a recording is the
/// game loop's business.
/// </summary>
public readonly record struct NeonCircleButton(Vector2 Centre, float Radius)
{
    /// <summary>
    /// True when the point is inside the circle.
    ///
    /// Distance, not the bounding box: a round button that responds in its corners is one
    /// that fires when the user aimed at the gap beside it, and the buttons sit close
    /// enough together for that to matter.
    /// </summary>
    public bool Contains(Point point)
    {
        var dx = point.X - Centre.X;
        var dy = point.Y - Centre.Y;
        return dx * dx + dy * dy <= Radius * Radius;
    }

    /// <summary>
    /// Draws the button.
    ///
    /// <paramref name="glow"/> runs 0 to 1 and drives the halo, so a caller can breathe it
    /// while recording and hold it steady otherwise. <paramref name="ripple"/> runs 0 to 1
    /// across one press and is skipped outside that range.
    /// </summary>
    public void Draw(
        TextRenderer renderer,
        Color accent,
        Color counter,
        string caption,
        string? subCaption,
        float glow,
        float ripple = -1f,
        bool pressed = false,
        bool enabled = true)
    {
        if (renderer == null || Radius <= 0f)
        {
            return;
        }

        // A disabled control is drawn in its own colour rather than at reduced opacity,
        // because everything here is stacked translucent shapes and fading the stack
        // washes it out unevenly.
        var live = enabled ? accent : Theme.Divider;
        var shade = enabled ? counter : Theme.Divider;

        DrawHalo(renderer, live, glow, enabled);
        DrawFace(renderer, live, shade, pressed);
        DrawRipple(renderer, live, ripple);
        DrawRim(renderer, live, pressed);
        DrawCaption(renderer, caption, subCaption, enabled);
    }

    /// <summary>The soft glow outside the rim. This is what makes it read as lit.</summary>
    private void DrawHalo(TextRenderer renderer, Color accent, float glow, bool enabled)
    {
        if (!enabled)
        {
            return;
        }

        var strength = 0.45f + 0.55f * Math.Clamp(glow, 0f, 1f);
        renderer.DrawCircle(CircleShape.Halo, Centre, Radius * 1.34f, Theme.WithAlpha(accent, 0.55f * strength));
    }

    /// <summary>
    /// The dish inside the rim: a dark face with a highlight sitting high, so the middle
    /// reads as recessed rather than as flat paint.
    /// </summary>
    private void DrawFace(TextRenderer renderer, Color accent, Color counter, bool pressed)
    {
        // Mostly background with a little accent in it, which is what stops the face
        // reading as a hole punched in the panel.
        var face = Theme.Mix(Theme.Mix(counter, Theme.Background, 0.22f), Theme.PanelRaised, 0.55f);

        // Inside the rim, not level with it: a face drawn at the same radius covers the
        // ring's inner half and leaves it looking like a thin outline rather than an edge.
        renderer.DrawCircle(CircleShape.Disc, Centre, Radius - RimWidth, face);

        // A press darkens rather than moves the button: shifting it would drag the halo
        // and the caption with it and read as a glitch at this size.
        var sheenStrength = pressed ? 0.10f : 0.22f;
        var sheenCentre = new Vector2(Centre.X, Centre.Y - Radius * 0.22f);
        renderer.DrawCircle(CircleShape.Sheen, sheenCentre, Radius * 0.88f, Theme.WithAlpha(accent, sheenStrength));
    }

    /// <summary>Thickness of the rim, scaled so a small button is not all edge.</summary>
    private float RimWidth => MathF.Max(2f, Radius * 0.06f);

    /// <summary>
    /// The ring running outward from a press. Often the only feedback there is before the
    /// first word is spoken.
    /// </summary>
    private void DrawRipple(TextRenderer renderer, Color accent, float ripple)
    {
        if (ripple <= 0f || ripple >= 1f)
        {
            return;
        }

        var radius = Radius * (0.45f + 0.85f * ripple);
        renderer.DrawCircle(CircleShape.Ring, Centre, radius, Theme.WithAlpha(accent, 0.7f * (1f - ripple)));
    }

    /// <summary>
    /// The hard edge. Drawn as an accent disc with the face laid back over it, because a
    /// ring of an exact thickness is one texture per thickness, and this is one texture
    /// for all of them.
    /// </summary>
    private void DrawRim(TextRenderer renderer, Color accent, bool pressed)
    {
        renderer.DrawCircle(CircleShape.Ring, Centre, Radius, Theme.WithAlpha(accent, pressed ? 1f : 0.85f));
    }

    /// <summary>
    /// The radius a circle needs for <paramref name="caption"/> to sit inside its rim.
    ///
    /// Chord, not diameter: text is laid across the middle of the circle, and sizing to
    /// the diameter lets the ends of a word poke through the curve on either side.
    /// </summary>
    public static float RadiusForCaption(TextRenderer renderer, string caption)
    {
        if (renderer == null || string.IsNullOrEmpty(caption))
        {
            return 0f;
        }

        var halfWidth = renderer.Body.MeasureWidth(caption) / 2f;
        var halfHeight = renderer.Body.LineHeight / 2f;

        // The circle through the corners of the text box, plus room for the rim.
        return MathF.Sqrt(halfWidth * halfWidth + halfHeight * halfHeight) + 10f;
    }

    private void DrawCaption(TextRenderer renderer, string caption, string? subCaption, bool enabled)
    {
        var textColor = enabled ? Theme.Text : Theme.TextDim;

        if (string.IsNullOrEmpty(subCaption))
        {
            // The heading face only on a button big enough to carry it; on the small ones
            // it is the reason the caption overflowed the circle.
            var single = Radius >= 40f ? renderer.Heading : renderer.Body;
            renderer.DrawTextCentred(single, caption, Centre.X, Centre.Y - single.LineHeight / 2f, textColor);
            return;
        }

        var atlas = renderer.Heading;

        // Two lines: the pair is centred as a block, not each line independently, or the
        // caption sits visibly high in the circle.
        var body = renderer.Body;
        var totalHeight = atlas.LineHeight + body.LineHeight;
        var top = Centre.Y - totalHeight / 2f;

        renderer.DrawTextCentred(atlas, caption, Centre.X, top, textColor);
        renderer.DrawTextCentred(body, subCaption, Centre.X, top + atlas.LineHeight, Theme.TextDim);
    }
}
