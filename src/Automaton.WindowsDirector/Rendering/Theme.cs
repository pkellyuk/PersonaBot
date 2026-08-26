using Microsoft.Xna.Framework;

namespace Automaton.WindowsDirector.Rendering;

/// <summary>
/// The Windows Director's palette.
///
/// The same roles the Android Helper's NeonTheme uses, so the two clients read as one
/// product: a dark ground, a cyan accent for the human, amber for work in progress, lime
/// for healthy, red for trouble. The values are not shared with Android because that
/// theme is built out of Android <c>Color</c> and drawables and nothing in it would
/// survive the trip; the role names are what carries across.
/// </summary>
public static class Theme
{
    /// <summary>The window behind everything.</summary>
    public static readonly Color Background = new(10, 14, 20);

    /// <summary>Panels sitting on the background: the transcript, the composer.</summary>
    public static readonly Color Panel = new(17, 23, 32);

    /// <summary>A panel that is focused or being pressed.</summary>
    public static readonly Color PanelRaised = new(25, 34, 46);

    /// <summary>Hairlines between regions.</summary>
    public static readonly Color Divider = new(38, 50, 66);

    /// <summary>Ordinary body text.</summary>
    public static readonly Color Text = new(226, 236, 246);

    /// <summary>Secondary text: hints, timestamps, the status strip's detail.</summary>
    public static readonly Color TextDim = new(126, 145, 166);

    /// <summary>The human's own words.</summary>
    public static readonly Color Cyan = new(64, 214, 255);

    /// <summary>Healthy, connected, on.</summary>
    public static readonly Color Lime = new(126, 231, 135);

    /// <summary>In progress, connecting, waiting.</summary>
    public static readonly Color Amber = new(255, 186, 84);

    /// <summary>Offline, failed, refused.</summary>
    public static readonly Color Alarm = new(255, 106, 106);

    /// <summary>What the Director said.</summary>
    public static readonly Color Director = new(186, 156, 255);

    /// <summary>The warm internal light reserved for TAL's eyes, core and shimmer.</summary>
    public static readonly Color Lantern = new(236, 228, 255);

    /// <summary>The cool, desaturated structure beneath TAL's lavender light.</summary>
    public static readonly Color Slate = new(94, 128, 168);

    /// <summary>Worker and status lines from the host.</summary>
    public static readonly Color Event = new(150, 170, 190);

    /// <summary>The talk button at rest. The Android Helper's idle accent.</summary>
    public static readonly Color Magenta = new(255, 74, 168);

    /// <summary>The counter-accent the rim and face are shaded towards.</summary>
    public static readonly Color Violet = new(150, 90, 255);

    /// <summary>
    /// Blends two colours. <paramref name="amount"/> is how much of
    /// <paramref name="from"/> survives, matching the Android theme's mix so the two
    /// clients' buttons shade the same way.
    /// </summary>
    public static Color Mix(Color from, Color to, float amount)
    {
        var keep = Math.Clamp(amount, 0f, 1f);
        var take = 1f - keep;

        return new Color(
            (byte)(from.R * keep + to.R * take),
            (byte)(from.G * keep + to.G * take),
            (byte)(from.B * keep + to.B * take),
            (byte)255);
    }

    /// <summary>The same colour at a different alpha.</summary>
    public static Color WithAlpha(Color color, float alpha) =>
        new(color.R, color.G, color.B, (byte)(Math.Clamp(alpha, 0f, 1f) * 255f));
}
