using System.Diagnostics;

namespace PersonaBot.Mascot;

/// <summary>
/// How the helper bot behaves, one setting for the whole app (Settings.HelperBot): every tab's Bot control switch,
/// Settings → Helper bot and Shift+F1 change it here, and the window and the switches follow <see cref="Changed"/>.
/// </summary>
public static class HelperBotMode
{
    public const string Helpful = "Helpful", Quiet = "Quiet", Off = "Off";

    /// <summary>The modes in the switch's order.</summary>
    public static readonly IReadOnlyList<string> All = [Helpful, Quiet, Off];

    /// <summary>What each does, for the switch's tooltip and Settings.</summary>
    public static string Explained => Loc.Text("Your helper bot. Helpful: it keeps you company by the pointer and tells you what things do as you go near them. " +
        "Quiet: it stays in its corner, watching, and says nothing. Off: no bot. (Shift+F1 switches between them; F1 gives the tour.)");

    /// <summary>A mode's name as the person sees it. The modes themselves stay English: they are saved in Settings.</summary>
    public static string Label(string mode) => mode switch
    {
        Quiet => Loc.Text("Quiet"),
        Off => Loc.Text("Off"),
        _ => Loc.Text("Helpful")
    };

    /// <summary>The current mode.</summary>
    public static string Current { get; private set; } = Helpful;

    /// <summary>Raised with the new mode when it changes.</summary>
    public static event Action<string>? Changed;

    /// <summary>A known mode for any setting value (unknown or empty: Helpful).</summary>
    public static string Normalize(string? mode) => All.FirstOrDefault(m => string.Equals(m, mode?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Helpful;

    /// <summary>The mode after <paramref name="mode"/> (Shift+F1): Helpful, Quiet, Off, and round again.</summary>
    public static string Next(string mode)
    {
        var index = All.ToList().IndexOf(Normalize(mode));
        return All[(index + 1) % All.Count];
    }

    /// <summary>Takes the mode from the settings at start, without announcing it.</summary>
    public static void Load(Settings? settings)
    {
        Current = Normalize(settings?.HelperBot);
        Trace.WriteLine($"HelperBotMode.Load: {Current}");
    }

    /// <summary>Sets the mode, saves it in <paramref name="settings"/> (unless <paramref name="save"/> is false), and tells everyone.</summary>
    public static void Set(string mode, Settings? settings, bool save = true)
    {
        var next = Normalize(mode);
        if (settings != null)
        {
            settings.HelperBot = next;
            if (save)
            {
                try { settings.Save(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.TraceWarning($"HelperBotMode.Set: couldn't save {next}: {ex.Message}"); }
            }
        }
        if (next == Current) return;
        Trace.WriteLine($"HelperBotMode.Set: {Current} -> {next} (saved={save && settings != null})");
        Current = next;
        Changed?.Invoke(next);
    }
}
