using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform;

namespace PersonaBot;

/// <summary>
/// The PersonaBot app icon (the Accountant), shared by every desktop host's window.
/// Assets/personabot.ico holds 16-48 px frames of the head-only icon and 64-256 px frames of
/// the full icon, so the title bar and taskbar each pick a frame drawn for their size.
/// The .exe icon (Windows) and the .icns (macOS bundle) come from the same Assets folder at build time.
/// </summary>
public static class AppIcon
{
    public static readonly Uri Resource = new("avares://PersonaBot.UI/Assets/personabot.ico");

    /// <summary>Loads the window icon, or returns null (the platform default) if the resource is missing.</summary>
    public static WindowIcon? Load()
    {
        Trace.WriteLine($"AppIcon.Load enter: {Resource}");
        if (!AssetLoader.Exists(Resource))
        {
            Trace.WriteLine("AppIcon.Load exit: resource missing, using the platform default icon");
            return null;
        }
        using var stream = AssetLoader.Open(Resource);
        var icon = new WindowIcon(stream);
        Trace.WriteLine("AppIcon.Load exit: icon loaded");
        return icon;
    }
}
