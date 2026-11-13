namespace PersonaBot.Android;

/// <summary>PersonaBot's Android log: logcat tag "PersonaBot". Read with: adb logcat -s PersonaBot</summary>
public static class PersonaBotLog
{
    public const string Tag = "PersonaBot";

    public static void Info(string message) => global::Android.Util.Log.Info(Tag, message ?? "(null)");

    public static void Warn(string message) => global::Android.Util.Log.Warn(Tag, message ?? "(null)");

    public static void Error(string message) => global::Android.Util.Log.Error(Tag, message ?? "(null)");
}
