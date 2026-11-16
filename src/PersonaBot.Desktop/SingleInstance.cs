using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PersonaBot;

/// <summary>
/// One PersonaBot per data folder. Two copies on the same folder would drive the same machines (two QEMUs on one
/// disk, two apps typing into one desktop), so the first copy holds a named mutex for the folder and a second copy
/// asks it to come to the front, then exits. A copy started with a different <c>--data-dir</c> has its own machines
/// and its own lock, so it can run alongside. The names are in the session's Local\ namespace (per signed-in user).
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private readonly string _folder;
    private RegisteredWaitHandle? _waiting;

    private SingleInstance(Mutex mutex, EventWaitHandle show, string folder)
    {
        _mutex = mutex;
        _show = show;
        _folder = folder;
    }

    /// <summary>
    /// Takes the lock for <paramref name="dataFolder"/>, or returns null when another PersonaBot holds it. A lock left by
    /// a copy that crashed (an abandoned mutex) is taken over.
    /// </summary>
    public static SingleInstance? TryAcquire(string dataFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataFolder);
        var name = NameFor(dataFolder);
        Trace.WriteLine($"SingleInstance.TryAcquire enter: {dataFolder} as {name}");
        var mutex = new Mutex(true, $@"Local\{name}-lock", out var created);
        var owned = created;
        if (!owned)
        {
            try
            {
                owned = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                // The last holder exited without letting go (it crashed or was killed): the lock is ours now.
                Trace.WriteLine("SingleInstance.TryAcquire: the previous PersonaBot left without releasing the lock; taking it over");
                owned = true;
            }
        }
        if (!owned)
        {
            Trace.WriteLine($"SingleInstance.TryAcquire exit: another PersonaBot is running on {dataFolder}");
            mutex.Dispose();
            return null;
        }
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}-show");
        Trace.WriteLine($"SingleInstance.TryAcquire exit: this PersonaBot holds {dataFolder}");
        return new SingleInstance(mutex, show, dataFolder);
    }

    /// <summary>Runs <paramref name="show"/> (on a pool thread) whenever a second copy asks this one to come forward.</summary>
    public void OnShowRequested(Action show)
    {
        ArgumentNullException.ThrowIfNull(show);
        Trace.WriteLine($"SingleInstance.OnShowRequested: listening for second copies on {_folder}");
        _waiting?.Unregister(null);
        _waiting = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) =>
        {
            Trace.WriteLine("SingleInstance: a second copy was started; bringing this window forward");
            show();
        }, null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>Asks the PersonaBot running on <paramref name="dataFolder"/> to bring its window forward.</summary>
    public static bool AskRunningToShow(string dataFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataFolder);
        var name = NameFor(dataFolder);
        Trace.WriteLine($"SingleInstance.AskRunningToShow enter: {dataFolder}");
        if (!EventWaitHandle.TryOpenExisting($@"Local\{name}-show", out var show))
        {
            Trace.WriteLine("SingleInstance.AskRunningToShow exit: the running copy isn't listening (still starting?)");
            return false;
        }
        using (show)
        {
            // Windows only lets the foreground process hand the foreground on: this copy was just started by the
            // user, so it may; let the running one take it.
            if (OperatingSystem.IsWindows()) AllowSetForegroundWindow(AsfwAny);
            show.Set();
        }
        Trace.WriteLine("SingleInstance.AskRunningToShow exit: asked");
        return true;
    }

    /// <summary>A name for the folder: the same folder however it's written (case, trailing separator).</summary>
    internal static string NameFor(string dataFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataFolder);
        var normal = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataFolder));
        if (OperatingSystem.IsWindows()) normal = normal.ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normal));
        return "PersonaBot-" + Convert.ToHexString(hash, 0, 12);
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Trace.WriteLine($"SingleInstance.Dispose: releasing {_folder}");
        _waiting?.Unregister(null);
        _waiting = null;
        _show.Dispose();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException ex)
        {
            // Released from a thread that doesn't own it: closing the handle below still frees it at exit.
            Trace.WriteLine($"SingleInstance.Dispose: {ex.Message}");
        }
        _mutex.Dispose();
    }

    private const int AsfwAny = -1;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
