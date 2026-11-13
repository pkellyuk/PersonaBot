namespace Waiter.Android;

/// <summary>WAITER's Android log: logcat tag "WAITER". Read with: adb logcat -s WAITER</summary>
public static class WaiterLog
{
    public const string Tag = "WAITER";

    public static void Info(string message) => global::Android.Util.Log.Info(Tag, message ?? "(null)");

    public static void Warn(string message) => global::Android.Util.Log.Warn(Tag, message ?? "(null)");

    public static void Error(string message) => global::Android.Util.Log.Error(Tag, message ?? "(null)");
}
