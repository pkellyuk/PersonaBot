namespace PersonaBot;

internal static class QemuAudio
{
    public static string Unavailable => Loc.Text("Windows audio unavailable");
    public static string RetryingWithoutSound => Loc.Text("Windows audio unavailable; starting the VM without sound.");

    // The DirectSound backend opens both Windows devices, even with an output-only guest codec.
    public static bool IsDirectSoundStartupFailure(string reason) =>
        reason.Contains("Could not initialize DirectSound", StringComparison.OrdinalIgnoreCase) ||
        reason.Contains("Could not create DirectSound", StringComparison.OrdinalIgnoreCase);
}
