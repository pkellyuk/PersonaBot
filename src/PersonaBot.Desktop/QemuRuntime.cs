using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

/// <summary>PersonaBot's Windows guest: Tiny Core Linux in QEMU with TCG, driven over QMP and a serial shell.</summary>
public sealed class QemuRuntime : IGuestRuntime, IQmpRuntime
{
    private Process? _process;
    private Task? _errors;
    private readonly SemaphoreSlim _captureGate = new(1);
    private bool _suspended;
    private readonly bool _startFresh;
    public bool Restored { get; private set; }
    public int CpuCount { get; private set; }
    public int MemoryMb { get; private set; }
    public static bool IsCheckpointTag(string tag) => GuestShellText.IsCheckpointTag(tag);
    public QmpClient Qmp { get; } = new();
    public GuestShell Shell { get; } = new();
    IGuestShell IGuestRuntime.Shell => Shell;
    public string Description => Accelerator == QemuAcceleration.Whpx ? "QEMU/WHPX" : "QEMU/TCG";

    /// <summary>The accelerator QEMU is running with: "whpx" or "tcg".</summary>
    public string Accelerator { get; private set; }

    /// <summary>Why WHPX was given up for this start, when it was; null otherwise.</summary>
    public string? AcceleratorFallback { get; private set; }
    public ScreenRect ScreenBounds { get; private set; }

    /// <summary>
    /// Follows the size the guest's screen really came up at, when its display couldn't do the one asked
    /// for: drawing and pointer input must match the real framebuffer.
    /// </summary>
    public void AdoptScreenSize(int width, int height)
    {
        if (width < 320 || height < 200)
        {
            System.Diagnostics.Trace.TraceWarning($"QemuRuntime.AdoptScreenSize: {width}x{height} isn't usable");
            throw new ArgumentException(Loc.Format("{0} × {1} is not a usable screen size.", width, height));
        }
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.AdoptScreenSize: {ScreenBounds.Width}x{ScreenBounds.Height} -> {width}x{height}");
        ScreenBounds = new ScreenRect(0, 0, width, height);
    }
    public ITextRecognizer? TextRecognizer => null;
    public bool SupportsCheckpoints => true;
    public IGuestInput CreateInput()
    {
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.CreateInput: QMP input, screen {ScreenBounds.Width}x{ScreenBounds.Height}");
        return new QemuInput(this);
    }
    public event Action? DisplayReady;
    public string DirectoryPath { get; }
    /// <param name="resolution">The guest screen size (the machine's); 1280 × 800 when not given.</param>
    /// <param name="accelerator">QemuAcceleration.Whpx or .Tcg; WHPX falls back to TCG when QEMU can't start with it.</param>
    public QemuRuntime(string directory, bool startFresh = false, GuestResolution? resolution = null, string accelerator = QemuAcceleration.Tcg)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(accelerator);
        DirectoryPath = directory;
        Accelerator = accelerator;
        _startFresh = startFresh;
        var screen = resolution ?? GuestResolution.Default;
        ScreenBounds = new ScreenRect(0, 0, screen.Width, screen.Height);
        System.Diagnostics.Trace.WriteLine($"QemuRuntime: created for {directory}, startFresh={startFresh}, {screen.Width}x{screen.Height}, {accelerator}");
    }

    public GuestResolution Resolution => new(ScreenBounds.Width, ScreenBounds.Height);
    private static int Port()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.Port: picked free loopback port {port}");
        return port;
    }
    public static IReadOnlyList<string> BuildArguments(Settings settings, int qmpPort, int serialPort, string accelerator = QemuAcceleration.Tcg)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return ["-name", "PersonaBot testing desktop", .. QemuAcceleration.Arguments(accelerator, "x86_64"),
            "-smp", settings.CpuCount.ToString(), "-m", settings.MemoryMb.ToString(),
            "-drive", "file=desktop.qcow2,format=qcow2,if=ide", "-kernel", "system/boot/vmlinuz64", "-initrd", "guest.gz",
            "-append", "loglevel=3 tce=sda1 home=sda1 opt=sda1 vga=normal nomodeset",
            "-vga", "std", "-display", "none", "-usb", "-device", "usb-tablet",
            "-nic", "user,model=e1000",
            "-qmp", $"tcp:127.0.0.1:{qmpPort},server=on,wait=off", "-serial", "file:guest-boot.log",
            "-serial", $"tcp:127.0.0.1:{serialPort},server=on,wait=off"];
    }
    public async Task StartAsync(Settings settings, CancellationToken token, SessionState? resume = null)
    {
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.StartAsync enter: {DirectoryPath}, startFresh={_startFresh}, resumeTag={resume?.SnapshotTag ?? "none"}, {Accelerator}");
        var startWatch = Stopwatch.StartNew();
        if (_startFresh) resume = null;
        var qmpPort = Port();
        var serialPort = Port();
        while (serialPort == qmpPort) serialPort = Port();
        CpuCount = resume?.SnapshotTag != null ? resume.CpuCount : settings.CpuCount;
        MemoryMb = resume?.SnapshotTag != null ? resume.MemoryMb : settings.MemoryMb;
        var launch = new Settings { CpuCount = CpuCount, MemoryMb = MemoryMb };
        if (resume?.SnapshotTag is { } checkpoint && !IsCheckpointTag(checkpoint))
        {
            System.Diagnostics.Trace.TraceError($"QemuRuntime.StartAsync: invalid checkpoint tag '{checkpoint}'");
            throw new IOException("Invalid VM checkpoint name.");
        }
        Restored = resume?.SnapshotTag != null;
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.StartAsync: qmp port {qmpPort}, serial port {serialPort}, {CpuCount} CPUs, {MemoryMb} MB, restoring={Restored}");
        var qemuLog = Path.Combine(DirectoryPath, "qemu.log");
        async Task<bool> LaunchAsync()
        {
            var info = new ProcessStartInfo(settings.QemuPath) { WorkingDirectory = DirectoryPath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var arg in BuildArguments(launch, qmpPort, serialPort, Accelerator)) info.ArgumentList.Add(arg);
            if (resume?.SnapshotTag is { } tag) { info.ArgumentList.Add("-loadvm"); info.ArgumentList.Add(tag); }
            System.Diagnostics.Trace.WriteLine($"QemuRuntime.StartAsync: launching with {Accelerator}, restoring={Restored}");
            var process = Process.Start(info) ?? throw new IOException(Loc.Text("QEMU could not start."));
            _process = process;
            System.Diagnostics.Trace.WriteLine($"QemuRuntime.StartAsync: QEMU pid {process.Id} started");
            _errors = Task.Run(async () => { var errors = await process.StandardError.ReadToEndAsync(); await File.WriteAllTextAsync(qemuLog, errors); });
            await Task.Delay(700, token);
            if (!process.HasExited) return true;
            await _errors;
            System.Diagnostics.Trace.TraceWarning($"QemuRuntime.StartAsync: QEMU pid {process.Id} exited at once with code {process.ExitCode} under {Accelerator}: {QemuLog.LastLine(qemuLog)}");
            return false;
        }
        if (!await LaunchAsync())
        {
            if (Accelerator != QemuAcceleration.Whpx)
            {
                System.Diagnostics.Trace.TraceError($"QemuRuntime.StartAsync: QEMU stopped under {Accelerator}; no fallback left");
                throw new IOException(Loc.Format("QEMU stopped{0}. Check Vm/qemu.log.", (QemuLog.LastLine(qemuLog) is { Length: > 0 } why ? ": " + why : "")));
            }
            // QEMU couldn't run the guest with the hypervisor: say why, and carry on under emulation.
            AcceleratorFallback = QemuLog.LastLine(qemuLog) is { Length: > 0 } reason ? reason : Loc.Text("QEMU stopped at once");
            System.Diagnostics.Trace.WriteLine($"QemuRuntime.StartAsync: WHPX failed ({AcceleratorFallback}); retrying with TCG");
            Accelerator = QemuAcceleration.Tcg;
            if (!await LaunchAsync())
            {
                System.Diagnostics.Trace.TraceError("QemuRuntime.StartAsync: QEMU stopped under TCG too");
                throw new IOException(Loc.Format("QEMU stopped{0}. Check Vm/qemu.log.", (QemuLog.LastLine(qemuLog) is { Length: > 0 } why ? ": " + why : "")));
            }
        }
        // With -loadvm, QEMU reads the whole saved RAM image before it answers QMP. Under TCG with
        // gigabytes of RAM that took longer than the default 15 s on a cold file cache, which
        // cancelled the restore ("The operation was canceled").
        var resumeWait = Restored ? TimeSpan.FromMinutes(10) : (TimeSpan?)null;
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.StartAsync: connecting QMP, restoring={Restored}, wait={resumeWait?.TotalMinutes ?? 0.25} min");
        await Qmp.ConnectAsync(qmpPort, token, resumeWait);
        if (Restored)
        {
            System.Diagnostics.Trace.WriteLine($"QemuRuntime.StartAsync: QMP up after {startWatch.Elapsed.TotalSeconds:0}s; continuing the restored guest");
            await Qmp.ExecuteAsync("cont", token: token, timeoutDuration: TimeSpan.FromMinutes(2));
        }
        DisplayReady?.Invoke();
        var bootLog = Path.Combine(DirectoryPath, "guest-boot.log");
        using var bootTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        bootTimeout.CancelAfter(TimeSpan.FromMinutes(4));
        if (!Restored) System.Diagnostics.Trace.WriteLine($"QemuRuntime.StartAsync: waiting up to 4 min for the boot-ready marker in {bootLog}");
        var bootWatch = Stopwatch.StartNew();
        try
        {
            while (!Restored && (!File.Exists(bootLog) || !GuestNames.SaysBootReady(ReadShared(bootLog))))
                await Task.Delay(500, bootTimeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            System.Diagnostics.Trace.TraceError($"QemuRuntime.StartAsync: the guest didn't report boot-ready within 4 min (QEMU running={_process?.HasExited == false})");
            throw;
        }
        if (!Restored) System.Diagnostics.Trace.WriteLine($"QemuRuntime.StartAsync: guest booted after {bootWatch.Elapsed.TotalSeconds:0}s; connecting the serial shell on port {serialPort}");
        await Task.Delay(1000, token);
        await Shell.ConnectAsync(serialPort, token);
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.StartAsync exit: ready after {startWatch.Elapsed.TotalSeconds:0}s, {Accelerator}, restored={Restored}");
    }
    public async Task SuspendAsync(string tag, CancellationToken token)
    {
        if (!IsCheckpointTag(tag))
        {
            System.Diagnostics.Trace.TraceWarning($"QemuRuntime.SuspendAsync: invalid checkpoint tag '{tag}'");
            throw new ArgumentException("Invalid checkpoint tag.");
        }
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.SuspendAsync enter: {tag}");
        var watch = Stopwatch.StartNew();
        await Qmp.ExecuteAsync("stop", token: token);
        try
        {
            var result = await Qmp.ExecuteAsync("human-monitor-command", new Dictionary<string, object> { ["command-line"] = "savevm " + tag }, token, TimeSpan.FromMinutes(10));
            System.Diagnostics.Trace.WriteLine($"QemuRuntime.SuspendAsync: savevm {tag} returned after {watch.Elapsed.TotalSeconds:0}s");
            if (!string.IsNullOrWhiteSpace(result.GetString())) throw new IOException(Loc.Format("QEMU checkpoint: {0}", result.GetString()));
            var snapshots = await Qmp.ExecuteAsync("human-monitor-command", new Dictionary<string, object> { ["command-line"] = "info snapshots" }, token);
            if (!(snapshots.GetString() ?? "").Contains(tag, StringComparison.Ordinal)) throw new IOException(Loc.Text("QEMU did not confirm the saved checkpoint."));
            _suspended = true;
            System.Diagnostics.Trace.WriteLine($"QemuRuntime.SuspendAsync exit: {tag} saved and confirmed in {watch.Elapsed.TotalSeconds:0}s");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"QemuRuntime.SuspendAsync: {tag} failed after {watch.Elapsed.TotalSeconds:0}s ({ex.GetType().Name}: {ex.Message}); resuming the guest");
            await ResumeAsync();
            throw;
        }
    }
    public async Task ResumeAsync()
    {
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.ResumeAsync enter: suspended={_suspended}");
        await Qmp.ExecuteAsync("cont"); _suspended = false;
        System.Diagnostics.Trace.WriteLine("QemuRuntime.ResumeAsync exit: guest running");
    }
    public async Task DeleteCheckpointAsync(string tag)
    {
        if (!IsCheckpointTag(tag))
        {
            System.Diagnostics.Trace.TraceWarning($"QemuRuntime.DeleteCheckpointAsync: ignoring invalid tag '{tag}'");
            return;
        }
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.DeleteCheckpointAsync enter: {tag}");
        await Qmp.ExecuteAsync("human-monitor-command", new Dictionary<string, object> { ["command-line"] = "delvm " + tag }, timeoutDuration: TimeSpan.FromMinutes(2));
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.DeleteCheckpointAsync exit: {tag} deleted");
    }
    public async Task<IReadOnlyList<GuestCheckpoint>> ListCheckpointsAsync(CancellationToken token)
    {
        var output = await Qmp.ExecuteAsync("human-monitor-command", new Dictionary<string, object> { ["command-line"] = "info snapshots" }, token);
        var checkpoints = GuestCheckpoints.ParseQemuInfoSnapshots(output.GetString() ?? "");
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.ListCheckpointsAsync: {checkpoints.Count} checkpoint(s)");
        return checkpoints;
    }
    /// <summary>
    /// Loads a checkpoint into the running VM. QEMU stops the guest, replaces its RAM and devices and
    /// carries on; the serial shell is resynchronised afterwards because its stream jumps to the
    /// checkpoint's moment.
    /// </summary>
    public async Task RestoreCheckpointAsync(string tag, CancellationToken token)
    {
        if (!IsCheckpointTag(tag))
        {
            System.Diagnostics.Trace.TraceWarning($"QemuRuntime.RestoreCheckpointAsync: invalid checkpoint tag '{tag}'");
            throw new ArgumentException("Invalid checkpoint tag.");
        }
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.RestoreCheckpointAsync enter: {tag}");
        var result = await Qmp.ExecuteAsync("human-monitor-command", new Dictionary<string, object> { ["command-line"] = "loadvm " + tag }, token, TimeSpan.FromMinutes(10));
        if (!string.IsNullOrWhiteSpace(result.GetString()))
        {
            // A snapshot keeps the CPU it was taken on: one saved under emulation may not load under the hypervisor.
            var hint = Accelerator == QemuAcceleration.Whpx ? Loc.Format(" If this snapshot was saved before the {0} was used, untick \"Use the {1}\" in the VM window, restart the machine (↻) and restore it again.", WindowsHypervisor.Name, WindowsHypervisor.Name) : "";
            System.Diagnostics.Trace.TraceError($"QemuRuntime.RestoreCheckpointAsync: loadvm {tag} under {Accelerator} said: {result.GetString()}");
            throw new IOException(Loc.Format("QEMU restore: {0}{1}", result.GetString(), hint));
        }
        var status = await Qmp.ExecuteAsync("query-status", token: token);
        var running = status.GetProperty("running").GetBoolean();
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.RestoreCheckpointAsync: {tag} loaded; running={running}{(running ? "" : ", continuing")}");
        if (!running) await Qmp.ExecuteAsync("cont", token: token);
        _suspended = false;
        using var sync = CancellationTokenSource.CreateLinkedTokenSource(token);
        sync.CancelAfter(TimeSpan.FromSeconds(30));
        await Shell.SynchronizeAsync(sync.Token);
        System.Diagnostics.Trace.WriteLine("QemuRuntime.RestoreCheckpointAsync exit");
    }
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
    public async Task<byte[]> CaptureAsync(CancellationToken token)
    {
        await _captureGate.WaitAsync(token);
        var path = Path.Combine(DirectoryPath, "screen.png");
        try
        {
            await Qmp.ExecuteAsync("screendump", new { filename = path, format = "png" }, token);
            return await File.ReadAllBytesAsync(path, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The viewer polls captures: only failures are logged here.
            System.Diagnostics.Trace.TraceWarning($"QemuRuntime.CaptureAsync: screendump to {path} failed: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally { _captureGate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.DisposeAsync enter: {DirectoryPath}, running={_process?.HasExited == false}");
        if (_process is { HasExited: false })
        {
            System.Diagnostics.Trace.WriteLine($"QemuRuntime.DisposeAsync: stopping QEMU, suspended={_suspended}");
            if (_suspended)
            {
                // Its RAM is already saved in a checkpoint: nothing in the guest needs to finish.
                using var quit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await Qmp.ExecuteAsync("quit", token: quit.Token); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine("QemuRuntime.DisposeAsync: quit: " + ex.Message); }
            }
            else
            {
                // A clean guest shutdown, so its persistent disk is never cut off mid-write. poweroff never
                // answers (the shell goes away with the guest), so the command times out and QEMU exits
                // when the guest powers off.
                using var command = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await Shell.ExecuteAsync("sync; poweroff", command.Token); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine("QemuRuntime.DisposeAsync: poweroff: " + ex.Message); }
            }
            using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await _process.WaitForExitAsync(exit.Token); }
            catch (OperationCanceledException)
            {
                System.Diagnostics.Trace.WriteLine("QemuRuntime.DisposeAsync: the guest did not power off within 60 s; stopping QEMU");
                if (!_process.HasExited) _process.Kill(true);
            }
        }
        await Shell.DisposeAsync();
        await Qmp.DisposeAsync();
        _process?.Dispose();
        System.Diagnostics.Trace.WriteLine("QemuRuntime.DisposeAsync exit");
    }
}
