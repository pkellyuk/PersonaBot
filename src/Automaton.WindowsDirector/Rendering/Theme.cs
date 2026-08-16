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

    /// <summary>Worker and status lines from the host.</summary>
    public static readonly Color Event = new(150, 170, 190);
}
