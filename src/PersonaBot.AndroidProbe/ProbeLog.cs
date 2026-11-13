using System.Text;

namespace PersonaBot.AndroidProbe;

/// <summary>
/// Writes every probe line to logcat (tag <see cref="Tag"/>) and to the current run's log file,
/// so results can be read with "adb logcat -s PersonaBotProbe" or pulled with run-as afterwards.
/// </summary>
public static class ProbeLog
{
    public const string Tag = "PersonaBotProbe";
    private static readonly object Sync = new();
    private static StreamWriter? _file;

    public static event Action<string>? LineWritten;

    public static void Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("A log path is required.", nameof(path));
        }

        lock (Sync)
        {
            _file?.Dispose();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _file = new StreamWriter(path, append: true, new UTF8Encoding(false)) { AutoFlush = true };
        }
        Info("log opened: " + path);
    }

    public static void Close()
    {
        lock (Sync)
        {
            _file?.Dispose();
            _file = null;
        }
    }

    public static void Info(string message)
    {
        Write(Android.Util.LogPriority.Info, message);
    }

    public static void Error(string message)
    {
        Write(Android.Util.LogPriority.Error, message);
    }

    private static void Write(Android.Util.LogPriority priority, string message)
    {
        var text = message ?? "(null)";
        // logcat truncates long entries; split so long command output survives.
        foreach (var line in text.Split('\n'))
        {
            Android.Util.Log.WriteLine(priority, Tag, line.Length == 0 ? " " : line);
        }

        var stamped = DateTimeOffset.Now.ToString("HH:mm:ss.fff") + " " + text;
        lock (Sync)
        {
            _file?.WriteLine(stamped);
        }
        LineWritten?.Invoke(stamped);
    }
}
