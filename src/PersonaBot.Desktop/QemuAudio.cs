namespace PersonaBot;

internal static class QemuAudio
{
    public const string Unavailable = "Windows audio unavailable";
    public const string RetryingWithoutSound = Unavailable + "; starting the VM without sound.";

    // The DirectSound backend opens both Windows devices, even with an output-only guest codec.
    public static bool IsDirectSoundStartupFailure(string reason) =>
        reason.Contains("Could not initialize DirectSound", StringComparison.OrdinalIgnoreCase) ||
        reason.Contains("Could not create DirectSound", StringComparison.OrdinalIgnoreCase);
}
