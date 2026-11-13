using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

/// <summary>PersonaBot's Windows guest: Tiny Core Linux in QEMU with TCG, driven over QMP and a serial shell.</summary>
public sealed class QemuRuntime : IGuestRuntime
{
    private Process? _process;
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
    public string Description => "QEMU/TCG";
    public ScreenRect ScreenBounds { get; } = new(0, 0, 1280, 800);
    public ITextRecognizer? TextRecognizer => null;
    public bool SupportsCheckpoints => true;
    public IGuestInput CreateInput() => new QemuInput(this);
    public event Action? DisplayReady;
    public string DirectoryPath { get; }
    public QemuRuntime(string directory, bool startFresh = false) { DirectoryPath = directory; _startFresh = startFresh; }
    private static int Port()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
    public static IReadOnlyList<string> BuildArguments(Settings settings, int qmpPort, int serialPort)
    {
        return ["-name", "PersonaBot testing desktop", "-accel", "tcg,thread=multi", "-cpu", "max",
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
        if (_startFresh) resume = null;
        var qmpPort = Port();
        var serialPort = Port();
        while (serialPort == qmpPort) serialPort = Port();
        var info = new ProcessStartInfo(settings.QemuPath) { WorkingDirectory = DirectoryPath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        CpuCount = resume?.SnapshotTag != null ? resume.CpuCount : settings.CpuCount;
        MemoryMb = resume?.SnapshotTag != null ? resume.MemoryMb : settings.MemoryMb;
        var launch = new Settings { CpuCount = CpuCount, MemoryMb = MemoryMb };
        foreach (var arg in BuildArguments(launch, qmpPort, serialPort)) info.ArgumentList.Add(arg);
        if (resume?.SnapshotTag is { } tag)
        {
            if (!IsCheckpointTag(tag)) throw new IOException("Invalid VM checkpoint name.");
            info.ArgumentList.Add("-loadvm"); info.ArgumentList.Add(tag);
            Restored = true;
        }
        _process = Process.Start(info) ?? throw new IOException("QEMU could not start.");
        _ = Task.Run(async () => { var errors = await _process.StandardError.ReadToEndAsync(); await File.WriteAllTextAsync(Path.Combine(DirectoryPath, "qemu.log"), errors); });
        await Task.Delay(700, token);
        if (_process.HasExited) throw new IOException("QEMU stopped. Check Vm/qemu.log.");
        // With -loadvm, QEMU reads the whole saved RAM image before it answers QMP. Under TCG with
        // gigabytes of RAM that took longer than the default 15 s on a cold file cache, which
        // cancelled the restore ("The operation was canceled").
        var resumeWait = Restored ? TimeSpan.FromMinutes(10) : (TimeSpan?)null;
        System.Diagnostics.Trace.WriteLine($"QemuRuntime.StartAsync: connecting QMP, restoring={Restored}, wait={resumeWait?.TotalMinutes ?? 0.25} min");
        await Qmp.ConnectAsync(qmpPort, token, resumeWait);
        if (Restored) await Qmp.ExecuteAsync("cont", token: token, timeoutDuration: TimeSpan.FromMinutes(2));
        DisplayReady?.Invoke();
        var bootLog = Path.Combine(DirectoryPath, "guest-boot.log");
        using var bootTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        bootTimeout.CancelAfter(TimeSpan.FromMinutes(4));
        while (!Restored && (!File.Exists(bootLog) || !ReadShared(bootLog).Contains("WAITER_BOOT_READY")))
            await Task.Delay(500, bootTimeout.Token);
        await Task.Delay(1000, token);
        await Shell.ConnectAsync(serialPort, token);
    }
    public async Task SuspendAsync(string tag, CancellationToken token)
    {
        if (!IsCheckpointTag(tag)) throw new ArgumentException("Invalid checkpoint tag.");
        await Qmp.ExecuteAsync("stop", token: token);
        try
        {
            var result = await Qmp.ExecuteAsync("human-monitor-command", new Dictionary<string, object> { ["command-line"] = "savevm " + tag }, token, TimeSpan.FromMinutes(3));
            if (!string.IsNullOrWhiteSpace(result.GetString())) throw new IOException("QEMU checkpoint: " + result.GetString());
            var snapshots = await Qmp.ExecuteAsync("human-monitor-command", new Dictionary<string, object> { ["command-line"] = "info snapshots" }, token);
            if (!(snapshots.GetString() ?? "").Contains(tag, StringComparison.Ordinal)) throw new IOException("QEMU did not confirm the saved checkpoint.");
            _suspended = true;
        }
        catch { await ResumeAsync(); throw; }
    }
    public async Task ResumeAsync()
    {
        await Qmp.ExecuteAsync("cont"); _suspended = false;
    }
    public async Task DeleteCheckpointAsync(string tag)
    {
        if (IsCheckpointTag(tag)) await Qmp.ExecuteAsync("human-monitor-command", new Dictionary<string, object> { ["command-line"] = "delvm " + tag });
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
        finally { _captureGate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        if (_process is { HasExited: false })
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (_suspended) { try { await Qmp.ExecuteAsync("quit", token: timeout.Token); } catch { } }
            else { try { await Shell.ExecuteAsync("sync; poweroff", timeout.Token); } catch { } }
            try { await _process.WaitForExitAsync(timeout.Token); } catch { if (!_process.HasExited) _process.Kill(true); }
        }
        await Shell.DisposeAsync();
        await Qmp.DisposeAsync();
        _process?.Dispose();
    }
}
