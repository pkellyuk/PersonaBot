using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot.Mac;

public sealed partial class MacQemuRuntime : IGuestRuntime, IBotDisplayHost
{
    private readonly string _directory;
    private readonly SemaphoreSlim _captureGate = new(1);
    private Process? _process;
    private Task? _errorPump;
    private FileStream? _ownership;
    private bool _disposed;
    public QmpClient Qmp { get; } = new();
    private GuestShell Transport { get; } = new();
    public IGuestShell Shell { get; }
    public ITextRecognizer TextRecognizer { get; }
    public string Description => "QEMU/HVF · Debian ARM64";
    public ScreenRect ScreenBounds { get; }
    public bool Restored => false;
    // Enable only after savevm/loadvm is verified with this virtual hardware and HVF.
    public bool SupportsCheckpoints => false;
    public int CpuCount { get; private set; }
    public int MemoryMb { get; private set; }
    public event Action? DisplayReady;

    /// <param name="resolution">The machine's screen size; 1280 × 800 when not given.</param>
    public MacQemuRuntime(string directory, GuestResolution? resolution = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        var screen = resolution ?? GuestResolution.Default;
        ScreenBounds = new ScreenRect(0, 0, screen.Width, screen.Height);
        Shell = new DesktopShell(Transport);
        TextRecognizer = new GuestTesseractRecognizer(Shell);
    }

    public static IReadOnlyList<string> BuildArguments(Settings settings, string firmwareDirectory, int qmpPort, int shellPort, GuestResolution? resolution = null, IReadOnlyList<int>? botPorts = null)
    {
        var screen = resolution ?? GuestResolution.Default;
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(firmwareDirectory);
        if (qmpPort is < 1 or > 65535 || shellPort is < 1 or > 65535 || qmpPort == shellPort)
        {
            throw new ArgumentOutOfRangeException(nameof(qmpPort), "Use two different valid loopback ports.");
        }
        if (settings.CpuCount is < 1 or > 64 || settings.MemoryMb is < 2048 or > 131072)
        {
            throw new ArgumentException("Invalid CPU or memory configuration.", nameof(settings));
        }
        MacLog.Write("MacQemuRuntime.BuildArguments enter/exit");
        var code = Path.Combine(firmwareDirectory, "edk2-aarch64-code.fd").Replace(",", ",,", StringComparison.Ordinal);
        return ["-name", "PersonaBot isolated Debian desktop", "-nodefaults", "-machine", "virt,gic-version=3",
            "-accel", "hvf", "-cpu", "host", "-smp", settings.CpuCount.ToString(), "-m", settings.MemoryMb.ToString(),
            "-drive", $"if=pflash,format=raw,readonly=on,file={code}",
            "-drive", "if=pflash,format=raw,file=uefi-vars.fd",
            "-drive", "file=desktop.qcow2,format=qcow2,if=virtio",
            "-drive", "file=seed.iso,format=raw,if=virtio,readonly=on",
            "-device", $"virtio-gpu-pci,xres={screen.Width},yres={screen.Height}", "-display", "none",
            "-device", "qemu-xhci", "-device", "usb-tablet", "-device", "usb-kbd",
            "-device", "virtio-rng-pci", "-nic", "user,model=virtio-net-pci" + (botPorts == null ? "" : BotDisplays.Forwards(botPorts)),
            "-qmp", $"tcp:127.0.0.1:{qmpPort},server=on,wait=off", "-monitor", "none",
            "-serial", "file:guest-boot.log", "-device", "virtio-serial-pci",
            "-chardev", $"socket,id=shell,host=127.0.0.1,port={shellPort},server=on,wait=off",
            "-device", "virtconsole,chardev=shell"];
    }

    private static int AvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async Task StartAsync(Settings settings, CancellationToken token, SessionState? resume = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_process != null)
        {
            throw new InvalidOperationException("This VM runtime was already started.");
        }
        if (resume?.SnapshotTag != null)
        {
            throw new IOException(Loc.Text("Mac RAM checkpoints are not supported. Use a Mac chat-only session."));
        }
        MacLog.Write("MacQemuRuntime.StartAsync enter");
        Directory.CreateDirectory(_directory);
        _ownership = new FileStream(Path.Combine(_directory, "runtime.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var qmpPort = AvailablePort();
        var shellPort = AvailablePort();
        while (qmpPort == shellPort)
        {
            shellPort = AvailablePort();
        }
        var ports = new HashSet<int> { qmpPort, shellPort };
        while (_botPorts.Count < BotDisplays.Count)
        {
            var port = AvailablePort();
            if (ports.Add(port)) _botPorts.Add(port);
        }
        CpuCount = settings.CpuCount;
        MemoryMb = settings.MemoryMb;
        var info = new ProcessStartInfo(settings.QemuPath)
        {
            WorkingDirectory = _directory, UseShellExecute = false, RedirectStandardError = true
        };
        foreach (var arg in BuildArguments(settings, MacVmImage.FirmwareDirectory(settings.QemuPath), qmpPort, shellPort, new GuestResolution(ScreenBounds.Width, ScreenBounds.Height), _botPorts))
        {
            info.ArgumentList.Add(arg);
        }
        await File.WriteAllTextAsync(Path.Combine(_directory, "guest-boot.log"), "", token);
        try
        {
            _process = Process.Start(info) ?? throw new IOException(Loc.Text("QEMU could not start."));
            _errorPump = RecordErrorsAsync(_process);
            // The listener appears before Linux boots, but only after QEMU initializes HVF.
            await Task.Delay(1000, token);
            ThrowIfExited();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await Qmp.ConnectAsync(qmpPort, token);
                    break;
                }
                catch (SocketException) when (attempt < 40)
                {
                    ThrowIfExited();
                    await Task.Delay(250, token);
                }
            }
            using var bootTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            bootTimeout.CancelAfter(TimeSpan.FromMinutes(25));
            var watch = Stopwatch.StartNew();
            var bootLog = Path.Combine(_directory, "guest-boot.log");
            while (true)
            {
                ThrowIfExited();
                var bootOutput = ReadBootLog(bootLog);
                if (GuestNames.SaysProvisionFailed(bootOutput))
                {
                    throw new IOException(Loc.Format("Linux desktop provisioning failed. Check the machine's guest-boot.log for {0} and the preceding package error.", GuestNames.ProvisionFailed));
                }
                if (GuestNames.SaysBootReady(bootOutput))
                {
                    break;
                }
                await Task.Delay(1000, bootTimeout.Token);
            }
            await ConnectGuestConsoleAsync(shellPort, bootTimeout.Token);
            DisplayReady?.Invoke();
            MacLog.Write($"MacQemuRuntime.StartAsync exit: guest ready after {watch.Elapsed.TotalSeconds:F1}s");
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            await DisposeAsync();
            throw new TimeoutException(Loc.Text("Debian setup did not become ready within 25 minutes. Check Vm/guest-boot.log for cloud-init or desktop errors."), ex);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private async Task ConnectGuestConsoleAsync(int port, CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            ThrowIfExited();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await Transport.ConnectAsync(port, deadline.Token);
                return;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is OperationCanceledException or IOException or SocketException)
            {
                if (attempt == 3)
                    throw new IOException(Loc.Text("Debian's desktop started, but the guest console did not respond after three attempts. Check Vm/guest-boot.log."), ex);
                MacLog.Write($"Guest console attempt {attempt} failed; reconnecting");
                await Task.Delay(1000, token);
            }
        }
    }

    private async Task RecordErrorsAsync(Process process)
    {
        using var writer = new StreamWriter(Path.Combine(_directory, "qemu.log")) { AutoFlush = true };
        while (await process.StandardError.ReadLineAsync() is { } line)
        {
            await writer.WriteLineAsync(line);
        }
    }

    private void ThrowIfExited()
    {
        if (_process is { HasExited: true })
        {
            throw new IOException(Loc.Format("QEMU stopped with code {0}. See Vm/qemu.log; HVF must be available to this process.", _process.ExitCode));
        }
    }

    private static string ReadBootLog(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public async Task<byte[]> CaptureAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        MacLog.Write("MacQemuRuntime.CaptureAsync enter");
        await _captureGate.WaitAsync(token);
        try
        {
            var path = Path.Combine(_directory, "screen.png");
            await Qmp.ExecuteAsync("screendump", new { filename = path, format = "png" }, token);
            var bytes = await File.ReadAllBytesAsync(path, token);
            MacLog.Write($"MacQemuRuntime.CaptureAsync exit: {bytes.Length} bytes");
            return bytes;
        }
        finally
        {
            _captureGate.Release();
        }
    }

    public IGuestInput CreateInput()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        MacLog.Write("MacQemuRuntime.CreateInput enter/exit");
        return new MacQemuInput(this);
    }

    public Task SuspendAsync(string tag, CancellationToken token) => throw new NotSupportedException(Loc.Text("HVF RAM checkpoints have not been verified."));
    public Task ResumeAsync() => throw new NotSupportedException(Loc.Text("HVF RAM checkpoints have not been verified."));
    public Task DeleteCheckpointAsync(string tag) => throw new NotSupportedException(Loc.Text("HVF RAM checkpoints have not been verified."));
    public Task<IReadOnlyList<GuestCheckpoint>> ListCheckpointsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<GuestCheckpoint>>([]);
    public Task RestoreCheckpointAsync(string tag, CancellationToken token) => throw new NotSupportedException(Loc.Text("HVF RAM checkpoints have not been verified."));

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        MacLog.Write("MacQemuRuntime.DisposeAsync enter");
        try
        {
            await DisposeBotDisplaysAsync();
            if (_process is { HasExited: false })
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                try
                {
                    await Shell.ExecuteAsync("sync; systemctl poweroff --no-block", timeout.Token);
                    await _process.WaitForExitAsync(timeout.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or NullReferenceException or InvalidOperationException)
                {
                    MacLog.Write("Graceful guest shutdown unavailable; stopping owned QEMU process");
                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                        await _process.WaitForExitAsync();
                    }
                }
            }
            await Transport.DisposeAsync();
            await Qmp.DisposeAsync();
            if (_errorPump != null)
            {
                await _errorPump;
            }
        }
        finally
        {
            _process?.Dispose();
            _ownership?.Dispose();
            MacLog.Write("MacQemuRuntime.DisposeAsync exit");
        }
    }

    private sealed class DesktopShell(GuestShell transport) : IGuestShell
    {
        public Task<string> ExecuteAsync(string script, CancellationToken token = default)
        {
            ArgumentNullException.ThrowIfNull(script);
            MacLog.Write("DesktopShell.ExecuteAsync enter: script content omitted");
            return transport.ExecuteAsync("export DISPLAY=:0 LANG=C.UTF-8 LC_ALL=C.UTF-8\n" + script, token);
        }

        public Task SynchronizeAsync(CancellationToken token) => transport.SynchronizeAsync(token);
    }
}
