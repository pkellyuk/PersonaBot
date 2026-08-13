namespace Automaton.Core.Services;

/// <summary>
/// The phone's stand-in for Core's <c>AutomatonDebug</c>.
///
/// The linked protocol sources log through this class. Core's real implementation
/// carries a syslog client and its config, which is a network dependency this app has
/// no use for - logcat is where an Android developer looks anyway. Same namespace and
/// same method names, so the linked files compile unchanged.
/// </summary>
public static class AutomatonDebug
{
    private const string Tag = "AutomatonHelper";

    /// <summary>Verbose protocol chatter. Off by default - the serializer logs every envelope.</summary>
    public static bool VerboseEnabled { get; set; }

    public static void Log(string message)
    {
        if (!VerboseEnabled)
        {
            return;
        }

        Android.Util.Log.Debug(Tag, message ?? "(null)");
    }

    public static void LogWarning(string message)
    {
        Android.Util.Log.Warn(Tag, message ?? "(null)");
    }

    public static void LogError(string message)
    {
        Android.Util.Log.Error(Tag, message ?? "(null)");
    }

    /// <summary>Always logged, regardless of <see cref="VerboseEnabled"/>. Used by this app's own code.</summary>
    public static void LogInfo(string message)
    {
        Android.Util.Log.Info(Tag, message ?? "(null)");
    }
}
