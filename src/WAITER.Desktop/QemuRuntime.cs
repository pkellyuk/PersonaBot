using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Waiter;

public sealed class QemuRuntime : IAsyncDisposable
{
    private Process? _process;
    private readonly SemaphoreSlim _captureGate = new(1);
    public QmpClient Qmp { get; } = new();
    public GuestShell Shell { get; } = new();
    public event Action? DisplayReady;
    public string DirectoryPath { get; }
    public QemuRuntime(string directory) => DirectoryPath = directory;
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
        return ["-name", "WAITER testing desktop", "-accel", "tcg,thread=multi", "-cpu", "max",
            "-smp", settings.CpuCount.ToString(), "-m", settings.MemoryMb.ToString(),
            "-drive", "file=desktop.qcow2,format=qcow2,if=ide", "-kernel", "system/boot/vmlinuz64", "-initrd", "guest.gz",
            "-append", "loglevel=3 tce=sda1 home=sda1 opt=sda1 vga=890",
            "-vga", "std", "-display", "none", "-usb", "-device", "usb-tablet",
            "-nic", "user,model=e1000",
            "-qmp", $"tcp:127.0.0.1:{qmpPort},server=on,wait=off", "-serial", "file:guest-boot.log",
            "-serial", $"tcp:127.0.0.1:{serialPort},server=on,wait=off"];
    }
    public async Task StartAsync(Settings settings, CancellationToken token)
    {
        var qmpPort = Port();
        var serialPort = Port();
        while (serialPort == qmpPort) serialPort = Port();
        var info = new ProcessStartInfo(settings.QemuPath) { WorkingDirectory = DirectoryPath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in BuildArguments(settings, qmpPort, serialPort)) info.ArgumentList.Add(arg);
        _process = Process.Start(info) ?? throw new IOException("QEMU could not start.");
        _ = Task.Run(async () => { var errors = await _process.StandardError.ReadToEndAsync(); await File.WriteAllTextAsync(Path.Combine(DirectoryPath, "qemu.log"), errors); });
        await Task.Delay(700, token);
        if (_process.HasExited) throw new IOException("QEMU stopped. Check Vm/qemu.log.");
        await Qmp.ConnectAsync(qmpPort, token);
        DisplayReady?.Invoke();
        var bootLog = Path.Combine(DirectoryPath, "guest-boot.log");
        using var bootTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        bootTimeout.CancelAfter(TimeSpan.FromMinutes(2));
        while (!File.Exists(bootLog) || !ReadShared(bootLog).Contains("WAITER_BOOT_READY"))
            await Task.Delay(500, bootTimeout.Token);
        await Task.Delay(1000, token);
        await Shell.ConnectAsync(serialPort, token);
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
            try { await Shell.ExecuteAsync("sync; poweroff", timeout.Token); } catch { }
            try { await _process.WaitForExitAsync(timeout.Token); } catch { if (!_process.HasExited) _process.Kill(true); }
        }
        await Shell.DisposeAsync();
        await Qmp.DisposeAsync();
        _process?.Dispose();
    }
}
