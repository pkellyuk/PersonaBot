using System.Diagnostics;
using System.Runtime.Versioning;

namespace Automaton.Core.Services.ComputerUse.VirtualBox;

/// <summary>
/// A connection to one running VirtualBox machine, through VirtualBox's own COM interface (XVPS.md).
///
/// Everything happens from the host - nothing of Automaton runs inside the guest: the screen comes
/// from the machine's display, and mouse and keyboard go in as if from its virtual devices. The COM
/// objects are used late-bound (dynamic), as PowerShell uses them, so no VirtualBox SDK or interop
/// assembly is needed; it works against whatever VirtualBox is installed.
///
/// The machine is locked in shared mode for the life of the connection, which is how a second
/// program attaches to a running machine without taking it over.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VirtualBoxMachine : IDisposable
{
    /// <summary>BitmapFormat_PNG: 'P','N','G',' ' as a little-endian int.</summary>
    private const int BitmapFormatPng = 0x20474E50;

    /// <summary>LockType_Shared - attach to a machine another process is running.</summary>
    private const int LockTypeShared = 1;

    private readonly object _gate = new();
    private dynamic? _client;
    private dynamic? _session;
    private dynamic? _console;
    private bool _disposed;

    public VirtualBoxMachine(string machineName)
    {
        if (string.IsNullOrWhiteSpace(machineName))
        {
            throw new ArgumentException("A VirtualBox machine name is required.", nameof(machineName));
        }

        MachineName = machineName.Trim();
    }

    public string MachineName { get; }

    /// <summary>The default VBoxManage.exe, for lifecycle steps the COM interface makes awkward.</summary>
    public static string VBoxManagePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Oracle", "VirtualBox", "VBoxManage.exe");

    /// <summary>Attaches to the running machine. Throws when VirtualBox or the machine is not there, or it is not running.</summary>
    public void Connect()
    {
        AutomatonDebug.Log($"[VBOX] VirtualBoxMachine.Connect: Entry - machine '{MachineName}'");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_console != null)
            {
                AutomatonDebug.Log("[VBOX] VirtualBoxMachine.Connect: Exit - already connected");
                return;
            }

            var clientType = Type.GetTypeFromProgID("VirtualBox.VirtualBoxClient");
            if (clientType == null)
            {
                throw new InvalidOperationException("VirtualBox is not installed on this computer (its COM class VirtualBox.VirtualBoxClient is not registered).");
            }

            _client = Activator.CreateInstance(clientType)!;
            dynamic machine;
            try
            {
                machine = _client.VirtualBox.FindMachine(MachineName);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"VirtualBox has no machine called '{MachineName}'.", ex);
            }

            _session = _client.Session;
            machine.LockMachine(_session, LockTypeShared);
            _console = _session.Console;
            if (_console == null)
            {
                Release();
                throw new InvalidOperationException($"The VirtualBox machine '{MachineName}' is not running.");
            }
        }

        AutomatonDebug.Log($"[VBOX] VirtualBoxMachine.Connect: Exit - attached to '{MachineName}'");
    }

    /// <summary>The guest screen's size in pixels.</summary>
    public (int Width, int Height) GetScreenSize()
    {
        var display = Console().Display;

        // The out parameters must match the interface's types exactly for COM to fill them:
        // ULONG width/height/bpp, and LONG for the origins and the GuestMonitorStatus enum.
        uint width = 0, height = 0, bitsPerPixel = 0;
        int xOrigin = 0, yOrigin = 0, status = 0;
        display.GetScreenResolution(0u, out width, out height, out bitsPerPixel, out xOrigin, out yOrigin, out status);
        if (width == 0 || height == 0)
        {
            throw new InvalidOperationException($"The VirtualBox machine '{MachineName}' reported no screen ({width}x{height}).");
        }

        return ((int)width, (int)height);
    }

    /// <summary>A PNG of the whole guest screen.</summary>
    public byte[] TakeScreenshotPng()
    {
        var stopwatch = Stopwatch.StartNew();
        var (width, height) = GetScreenSize();
        byte[] png = Console().Display.TakeScreenShotToArray(0, width, height, BitmapFormatPng);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[VBOX] VirtualBoxMachine.TakeScreenshotPng: {width}x{height}, {png.Length / 1024} KB in {stopwatch.ElapsedMilliseconds} ms");
        return png;
    }

    /// <summary>VirtualBox's BitmapFormat_BGRA: four bytes a pixel, blue first, no compression.</summary>
    private const uint BitmapFormatBgra = 0x41524742;

    private long _rawCaptures;

    /// <summary>
    /// The screen as raw BGRA pixels (width x height x 4 bytes) - for live viewers. About 10 ms
    /// against 130-260 ms for a PNG, which VirtualBox compresses every time (measured 25 Oct 2026).
    /// The fourth byte is not reliably alpha: treat the pixels as opaque.
    /// </summary>
    public byte[] TakeScreenshotBgra(int width, int height)
    {
        var stopwatch = Stopwatch.StartNew();
        byte[] pixels = Console().Display.TakeScreenShotToArray(0, width, height, BitmapFormatBgra);
        var count = Interlocked.Increment(ref _rawCaptures);

        // Ten a second while someone drives: logged only when slow, and every 200th, so the
        // syslog sees the pace without being flooded by it.
        if (stopwatch.ElapsedMilliseconds > 50 || count == 1 || count % 200 == 0)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[VBOX] VirtualBoxMachine.TakeScreenshotBgra: {width}x{height} in {stopwatch.ElapsedMilliseconds} ms (capture {count})");
        }

        return pixels;
    }

    /// <summary>Whether the guest is listening to absolute pointer positions (a USB tablet the guest has picked up).</summary>
    /// <remarks>VirtualBox's BOOL properties arrive as 0 or 1 through late binding, not as a bool.</remarks>
    public bool MouseTakesAbsolute => Convert.ToInt32(Console().Mouse.AbsoluteSupported) != 0;

    /// <summary>
    /// Puts the pointer at a guest pixel with the given buttons held (1 left, 2 right, 4 middle).
    /// VirtualBox counts pixels from 1, so 0-based screen points are shifted here.
    /// </summary>
    public void MouseAbsolute(int x, int y, int buttons, int wheel = 0, int horizontalWheel = 0)
    {
        Console().Mouse.PutMouseEventAbsolute(x + 1, y + 1, wheel, horizontalWheel, buttons);
    }

    /// <summary>A relative pointer move, for guests that do not take absolute positions.</summary>
    public void MouseRelative(int dx, int dy, int buttons, int wheel = 0, int horizontalWheel = 0)
    {
        Console().Mouse.PutMouseEvent(dx, dy, wheel, horizontalWheel, buttons);
    }

    /// <summary>Sends PS/2 set-1 scancodes (make and break codes, with 0xE0 prefixes for extended keys).</summary>
    public void PutScancodes(IReadOnlyList<int> scancodes)
    {
        if (scancodes == null || scancodes.Count == 0)
        {
            return;
        }

        Console().Keyboard.PutScancodes(scancodes.ToArray());
    }

    private dynamic Console()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _console ?? throw new InvalidOperationException($"Not connected to the VirtualBox machine '{MachineName}'. Call Connect first.");
        }
    }

    private void Release()
    {
        try
        {
            _session?.UnlockMachine();
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"[VBOX] VirtualBoxMachine.Release: unlock failed ({ex.Message}) - the machine may already have stopped");
        }

        _console = null;
        _session = null;
        _client = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Release();
        }

        AutomatonDebug.Log($"[VBOX] VirtualBoxMachine.Dispose: released '{MachineName}'");
    }
}
