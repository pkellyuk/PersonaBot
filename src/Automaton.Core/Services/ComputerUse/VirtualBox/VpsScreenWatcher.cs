using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Automaton.Core.Services.ComputerUse.VirtualBox;

/// <summary>
/// A picture of the VPS's screen, for the Computer pane and the phones: raw BGRA pixels (taken in
/// about 10 ms, against a quarter of a second for a PNG), and a hash of them, so a viewer can tell
/// an unchanged screen without looking at it.
/// </summary>
public sealed class VpsScreenFrame
{
    public VpsScreenFrame(byte[] bgra, int width, int height, DateTime capturedUtc)
    {
        Bgra = bgra ?? throw new ArgumentNullException(nameof(bgra));
        if (bgra.Length < width * height * 4)
        {
            throw new ArgumentException($"{bgra.Length} bytes is not a {width}x{height} BGRA picture.", nameof(bgra));
        }

        Width = width;
        Height = height;
        CapturedUtc = capturedUtc;
        Hash = Convert.ToHexString(SHA256.HashData(bgra));
    }

    /// <summary>Four bytes a pixel, blue first, rows top down; the fourth byte is not alpha - show it opaque.</summary>
    public byte[] Bgra { get; }

    /// <summary>The same screen hashes the same.</summary>
    public string Hash { get; }

    public int Width { get; }

    public int Height { get; }

    public DateTime CapturedUtc { get; }
}

/// <summary>
/// Watches the VPS for the Computer pane (XVPS.md §4.5): its state every few seconds, and while it
/// runs, its screen every second or so. Uses its own connection to the machine - VirtualBox lets
/// several share one - so it shows the VPS whichever process (desktop or chat host) is driving it,
/// and never touches a computer-use session.
///
/// One background thread; events are raised on it, so subscribers marshal to their UI thread.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VpsScreenWatcher : IDisposable
{
    private static readonly TimeSpan StateInterval = TimeSpan.FromSeconds(4);

    private readonly VirtualBoxVps _vps;
    private long _frameIntervalTicks;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private string? _lastState;
    private int _framesWanted;

    public VpsScreenWatcher(VirtualBoxVps vps, TimeSpan frameInterval)
    {
        _vps = vps ?? throw new ArgumentNullException(nameof(vps));
        if (frameInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(frameInterval), frameInterval, "The frame interval must be positive.");
        }

        _frameIntervalTicks = frameInterval.Ticks;
        _defaultFrameInterval = frameInterval;
    }

    /// <summary>The machine's state changed: "running", "poweroff", "restoring" ..., or null when there is no VPS.</summary>
    public event EventHandler<string?>? StateChanged;

    /// <summary>A new picture of the screen. Only while frames are wanted and the machine is running.</summary>
    public event EventHandler<VpsScreenFrame>? FrameCaptured;

    /// <summary>
    /// Time between pictures: the shortest any viewer has asked for (<see cref="SetDemand"/>).
    /// Short while someone drives the VPS, so what they do shows up promptly; the usual pace is
    /// plenty for watching the model.
    /// </summary>
    public TimeSpan FrameInterval => TimeSpan.FromTicks(Interlocked.Read(ref _frameIntervalTicks));

    // Who wants pictures, and how often: the desktop's Computer pane, and each phone watching
    // (XADVPS.md). One watcher serves them all - one capture, however many are looking.
    private readonly Dictionary<string, TimeSpan> _demands = new(StringComparer.Ordinal);
    private readonly TimeSpan _defaultFrameInterval;

    /// <summary>
    /// Says whether <paramref name="who"/> wants pictures, and how often; null when it no longer
    /// does. Pictures are taken while anyone wants them, at the shortest interval asked for.
    /// </summary>
    public void SetDemand(string who, TimeSpan? interval)
    {
        if (string.IsNullOrWhiteSpace(who))
        {
            throw new ArgumentException("Who wants the pictures is required.", nameof(who));
        }

        if (interval is { } wanted && wanted <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "The frame interval must be positive.");
        }

        bool anyone;
        TimeSpan shortest;
        lock (_gate)
        {
            if (interval is { } value)
            {
                _demands[who] = value;
            }
            else
            {
                _demands.Remove(who);
            }

            anyone = _demands.Count > 0;
            shortest = anyone ? _demands.Values.Min() : _defaultFrameInterval;
        }

        var changed = (Volatile.Read(ref _framesWanted) == 1) != anyone || FrameInterval != shortest;
        Volatile.Write(ref _framesWanted, anyone ? 1 : 0);
        Interlocked.Exchange(ref _frameIntervalTicks, shortest.Ticks);
        if (changed)
        {
            AutomatonDebug.Log($"[VBOX] VpsScreenWatcher.SetDemand: '{who}' {(interval is { } i ? $"wants pictures every {i.TotalMilliseconds:0} ms" : "no longer wants pictures")}; now {(anyone ? $"capturing every {shortest.TotalMilliseconds:0} ms" : "not capturing")}");
            _poke.Set();
        }
    }

    /// <summary>The state last seen; null before the first check or when there is no VPS.</summary>
    public string? State
    {
        get
        {
            lock (_gate)
            {
                return _lastState;
            }
        }
    }

    /// <summary>
    /// Whether pictures are captured. State is always watched; screenshots only while something is
    /// showing them, since each costs a quarter of a second of the VM's display.
    /// </summary>
    public bool FramesWanted => Volatile.Read(ref _framesWanted) == 1;

    public void Start()
    {
        AutomatonDebug.Log("[VBOX] VpsScreenWatcher.Start: Entry");
        lock (_gate)
        {
            if (_thread != null)
            {
                AutomatonDebug.Log("[VBOX] VpsScreenWatcher.Start: Exit - already running");
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _thread = new Thread(() => Run(token))
            {
                IsBackground = true,
                Name = "VPS screen watcher"
            };
            _thread.Start();
        }

        AutomatonDebug.Log("[VBOX] VpsScreenWatcher.Start: Exit - watching");
    }

    /// <summary>Checks the state now instead of at the next interval, e.g. straight after Start or Stop was pressed.</summary>
    public void Poke()
    {
        lock (_gate)
        {
            _poke.Set();
        }
    }

    private readonly AutoResetEvent _poke = new(false);

    private void Run(CancellationToken token)
    {
        AutomatonDebug.Log("[VBOX] VpsScreenWatcher.Run: Entry");
        VirtualBoxMachine? machine = null;
        var nextStateCheck = DateTime.MinValue;
        string? state = null;
        var frameFailures = 0;

        try
        {
            while (!token.IsCancellationRequested)
            {
                if (DateTime.UtcNow >= nextStateCheck)
                {
                    nextStateCheck = DateTime.UtcNow + StateInterval;
                    if (TryReadState(out var read))
                    {
                        state = read;
                        PublishState(state);
                    }
                }

                var running = string.Equals(state, "running", StringComparison.OrdinalIgnoreCase);
                if (!running && machine != null)
                {
                    AutomatonDebug.Log($"[VBOX] VpsScreenWatcher.Run: the VPS is {state}; letting go of it");
                    machine.Dispose();
                    machine = null;
                }

                var captureStarted = DateTime.UtcNow;
                if (running && FramesWanted)
                {
                    machine = CaptureFrame(machine, ref frameFailures);
                }

                // The pace counts from the start of a capture, so ten a second is ten, not eight.
                var wait = running && FramesWanted
                    ? FrameInterval - (DateTime.UtcNow - captureStarted)
                    : StateInterval;
                if (wait < TimeSpan.FromMilliseconds(10))
                {
                    wait = TimeSpan.FromMilliseconds(10);
                }
                if (WaitHandle.WaitAny(new[] { token.WaitHandle, _poke }, wait) == 1)
                {
                    nextStateCheck = DateTime.MinValue;
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[VBOX] VpsScreenWatcher.Run: stopped by {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            machine?.Dispose();
            AutomatonDebug.Log("[VBOX] VpsScreenWatcher.Run: Exit");
        }
    }

    /// <summary>False when VirtualBox could not say, which it briefly cannot while starting the machine; the last state stands.</summary>
    private bool TryReadState(out string? state)
    {
        try
        {
            state = _vps.GetState();
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"[VBOX] VpsScreenWatcher.TryReadState: no state this time, keeping '{State ?? "(none)"}' ({ex.Message})");
            state = null;
            return false;
        }
    }

    private void PublishState(string? state)
    {
        lock (_gate)
        {
            if (string.Equals(state, _lastState, StringComparison.Ordinal))
            {
                return;
            }

            AutomatonDebug.Log($"[VBOX] VpsScreenWatcher.PublishState: '{_lastState ?? "(none)"}' -> '{state ?? "(no VPS)"}'");
            _lastState = state;
        }

        try
        {
            StateChanged?.Invoke(this, state);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[VBOX] VpsScreenWatcher.PublishState: a subscriber threw, ignoring: {ex.Message}");
        }
    }

    /// <summary>Takes one picture, connecting first if needed. Returns the connection to keep, or null after a failure.</summary>
    private VirtualBoxMachine? CaptureFrame(VirtualBoxMachine? machine, ref int failures)
    {
        try
        {
            if (machine == null)
            {
                machine = new VirtualBoxMachine(_vps.Name);
                machine.Connect();
                AutomatonDebug.Log($"[VBOX] VpsScreenWatcher.CaptureFrame: connected to '{_vps.Name}'");
            }

            var (width, height) = machine.GetScreenSize();
            var pixels = machine.TakeScreenshotBgra(width, height);
            failures = 0;

            try
            {
                FrameCaptured?.Invoke(this, new VpsScreenFrame(pixels, width, height, DateTime.UtcNow));
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[VBOX] VpsScreenWatcher.CaptureFrame: a subscriber threw, ignoring: {ex.Message}");
            }

            return machine;
        }
        catch (Exception ex)
        {
            // Booting, restoring or mid-resize: the screen is not there for a moment. Reconnect next
            // time; log the first failure of a run and every 20th so a stuck one still shows up.
            failures++;
            if (failures == 1 || failures % 20 == 0)
            {
                AutomatonDebug.Log($"[VBOX] VpsScreenWatcher.CaptureFrame: no picture ({failures} in a row): {ex.Message}");
            }

            machine?.Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        AutomatonDebug.Log("[VBOX] VpsScreenWatcher.Dispose: Entry");
        Thread? thread;
        lock (_gate)
        {
            _cts?.Cancel();
            thread = _thread;
            _thread = null;
        }

        thread?.Join(TimeSpan.FromSeconds(5));
        _cts?.Dispose();
        _cts = null;
        AutomatonDebug.Log("[VBOX] VpsScreenWatcher.Dispose: Exit");
    }
}
