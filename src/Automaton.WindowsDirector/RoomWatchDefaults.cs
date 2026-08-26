using Automaton.Core.Services;

namespace Automaton.WindowsDirector;

/// <summary>
/// The room watch's tunable numbers, with the range each one is allowed to take.
///
/// Clamped on both read and write, exactly as <c>DirectorAutoSend.ClampPauseMs</c> is: a
/// value edited by hand in the JSON file, or written by an older build that had different
/// limits, must not be able to produce a camera that fires every 50ms or a threshold that
/// nothing can ever cross. Being a separate class with pure static methods is what lets
/// <c>Automaton.WindowsDirectorCheck</c> assert the limits without a window or a camera.
/// </summary>
public static class RoomWatchDefaults
{
    /// <summary>
    /// Seconds between snapshots.
    ///
    /// Twenty rather than something faster because a still frame is genuinely free - the
    /// pixel gate throws it away locally - but a frame that has changed costs a capture,
    /// an upload and a vision turn. Twenty seconds notices someone walking in without
    /// making the camera light a strobe.
    /// </summary>
    public const int SnapshotSecondsDefault = 20;

    /// <summary>
    /// One second, which in practice means "as often as the camera can manage".
    ///
    /// A shot takes about a second, so the interval stops being the limit here and the
    /// camera becomes it - <c>_roomCaptureRunning</c> already stops the timer stacking
    /// requests behind a slow one. Nothing downstream is put under more load by this than
    /// by a longer interval: a frame that has not changed still dies at the local gate,
    /// and a frame that has still waits behind the vision turn, which measured 3.7 to
    /// 4.4 seconds and drops anything arriving while it runs. What a shorter interval buys
    /// is noticing sooner, not looking harder.
    ///
    /// The cost is that the camera is then busy continuously - the indicator light stays
    /// on, nothing else on the machine can open it, and a driver that is going to wedge
    /// has more chances to.
    /// </summary>
    public const int SnapshotSecondsMinimum = 1;

    /// <summary>Ten minutes. Past this the feature has stopped being "watching the room".</summary>
    public const int SnapshotSecondsMaximum = 600;

    /// <summary>
    /// How much a downscaled cell must move, in greyscale levels out of 255, before the
    /// frame is worth sending.
    ///
    /// Six is a little above sensor noise on the webcam this was built against and well
    /// below a person moving through the shot. Raise it in a room with a flickering
    /// screen in view; lower it to notice smaller things at the cost of more turns.
    /// </summary>
    public const int ChangeThresholdDefault = 6;

    public const int ChangeThresholdMinimum = 1;

    /// <summary>Past a quarter of the range, only a scene change would ever trip it.</summary>
    public const int ChangeThresholdMaximum = 64;

    /// <summary>
    /// Minutes after which a frame is sent whether or not anything moved.
    ///
    /// The pixel gate is a change detector, not a truth detector: a room rearranged one
    /// small thing at a time, each below the threshold, would never trip it, and the
    /// host's memory of the room would drift further from reality with every hour. This
    /// is the cheap correction for that.
    /// </summary>
    public const int ReanchorMinutesDefault = 10;

    public const int ReanchorMinutesMinimum = 1;

    /// <summary>Four hours. Longer than this and the memory is no longer being corrected.</summary>
    public const int ReanchorMinutesMaximum = 240;

    /// <summary>Mouse-look degrees per pixel, as a percentage. 100 is one degree per eight pixels.</summary>
    public const int MouseLookSensitivityDefault = 50;

    public const int MouseLookSensitivityMinimum = 5;

    public const int MouseLookSensitivityMaximum = 400;

    public static int ClampSnapshotSeconds(int seconds) =>
        Clamp(seconds, SnapshotSecondsMinimum, SnapshotSecondsMaximum, SnapshotSecondsDefault, nameof(ClampSnapshotSeconds));

    public static int ClampChangeThreshold(int threshold) =>
        Clamp(threshold, ChangeThresholdMinimum, ChangeThresholdMaximum, ChangeThresholdDefault, nameof(ClampChangeThreshold));

    public static int ClampReanchorMinutes(int minutes) =>
        Clamp(minutes, ReanchorMinutesMinimum, ReanchorMinutesMaximum, ReanchorMinutesDefault, nameof(ClampReanchorMinutes));

    public static int ClampMouseLookSensitivity(int sensitivity) =>
        Clamp(
            sensitivity,
            MouseLookSensitivityMinimum,
            MouseLookSensitivityMaximum,
            MouseLookSensitivityDefault,
            nameof(ClampMouseLookSensitivity));

    /// <summary>
    /// Brings a value inside its range, treating zero and negatives as "never set" and
    /// answering with the default rather than the minimum.
    ///
    /// The distinction matters: a settings file written before a field existed
    /// deserialises it as zero, and clamping that to the minimum would silently opt every
    /// existing install into the fastest possible snapshot interval.
    /// </summary>
    private static int Clamp(int value, int minimum, int maximum, int fallback, string caller)
    {
        if (value <= 0)
        {
            return fallback;
        }

        if (value < minimum)
        {
            AutomatonDebug.LogWarning($"RoomWatchDefaults.{caller}: {value} is below {minimum}, using {minimum}");
            return minimum;
        }

        if (value > maximum)
        {
            AutomatonDebug.LogWarning($"RoomWatchDefaults.{caller}: {value} is above {maximum}, using {maximum}");
            return maximum;
        }

        return value;
    }
}
