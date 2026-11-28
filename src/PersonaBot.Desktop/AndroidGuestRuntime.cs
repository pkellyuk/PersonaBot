using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

internal sealed class AndroidGuestRuntime(Machine machine, Action<string> progress, string accelerator = QemuAcceleration.Tcg) : IGuestRuntime, IGuestDisplayStream
{
    private readonly AndroidImage _image = AndroidGuestInstaller.For(machine) ?? throw new ArgumentException(Loc.Format("{0} has no Android image for {1}.", machine.Name, machine.ArchitectureName));
    private Process? _process;
    private Task? _errors;
    private readonly QmpClient _qmp = new();
    private readonly SemaphoreSlim _capture = new(1);
    private QemuFramebuffer? _screenshots;
    private AndroidAdbShell? _shell;
    private int _displayPort;
    private bool _disposed;
    private string? _gpuFallback;
    private string _soundStatus = Loc.Text("Sound not checked");
    // The Android 17 Cuttlefish image's scanout swaps red and blue relative to its own screencap.
    private QemuFramebuffer CreateFramebuffer() => new(swapRedAndBlue: _image.CacheName == "17-x86_64");
    public string Description => $"{_image.Label} · QEMU/{(Emulated ? "TCG" : "WHPX")}";
    /// <summary>True when the guest's CPU is emulated rather than run by the Windows hypervisor.</summary>
    internal bool Emulated => accelerator != QemuAcceleration.Whpx;
    public string GraphicsStatus => (Loc.Format("Software graphics (SwiftShader){0}", (_gpuFallback == null ? "" : " · " + _gpuFallback))) + " · " + _soundStatus;
    public bool Restored => false;
    public ScreenRect ScreenBounds { get; private set; } = new(0, 0, machine.ScreenWidth, machine.ScreenHeight);
    public IGuestShell Shell => _shell ?? throw new InvalidOperationException(Loc.Text("Android has not started."));
    public ITextRecognizer? TextRecognizer => null;
    public bool SupportsCheckpoints => false;
    public int CpuCount { get; private set; }
    public int MemoryMb { get; private set; }
    public event Action? DisplayReady;

    /// <summary>
    /// QEMU's arguments. ARM64 is the "virt" board, always emulated on a PC. x86-64 is a q35 PC that can use the
    /// Windows hypervisor; its first serial port is a loopback socket for <see cref="AndroidSerialConsole"/>.
    /// </summary>
    internal static IReadOnlyList<string> Arguments(Machine machine, int cpus, int memory, int qmp, int adb, int display, int console = 0, string accelerator = QemuAcceleration.Tcg, bool sound = false)
    {
        var image = AndroidGuestInstaller.For(machine) ?? throw new ArgumentException(Loc.Format("{0} has no Android image for {1}.", machine.Name, machine.ArchitectureName));
        var arm = machine.Architecture == "aarch64";
        int[] ports = arm ? [qmp, adb, display] : [qmp, adb, display, console];
        if (ports.Distinct().Count() != ports.Length || ports.Any(p => p < 5900 || p > 65535))
            throw new ArgumentException($"Android needs {ports.Length} different loopback ports.");
        var files = Path.Combine(image.Cache, "image");
        var arguments = new List<string> { "-name", "PersonaBot " + machine.Name, "-nodefaults" };
        if (arm) arguments.AddRange(["-machine", "virt,gic-version=3,highmem=on,highmem-ecam=off", "-accel", "tcg,thread=multi", "-cpu", "max"]);
        else arguments.AddRange(["-machine", "q35", .. QemuAcceleration.Arguments(accelerator, machine.Architecture)]);
        arguments.AddRange(
        [
            "-smp", cpus.ToString(), "-m", memory.ToString(),
            "-kernel", Path.Combine(files, "kernel"), "-initrd", Path.Combine(files, "initrd.img"),
            "-drive", "file=desktop.qcow2,format=qcow2,if=none,id=os", "-device", "virtio-blk-pci,drive=os,addr=01.0",
            "-drive", "file=userdata.qcow2,format=qcow2,if=none,id=data", "-device", "virtio-blk-pci,drive=data,addr=05.0",
            "-netdev", $"user,id=net0,hostfwd=tcp:127.0.0.1:{adb}-10.0.2.15:5555", "-device", "virtio-net-pci,netdev=net0,addr=02.0,romfile=",
            "-device", $"virtio-gpu-pci,addr=03.0,xres={machine.ScreenWidth},yres={machine.ScreenHeight}",
            "-device", $"virtio-serial-pci,addr=04.0,max_ports={(arm ? 16 : 31)}",
            "-device", "qemu-xhci,addr=06.0", "-device", "usb-kbd", "-device", "usb-tablet"
        ]);
        if (arm || sound) arguments.AddRange(["-audiodev", sound ? "dsound,id=audio0" : "none,id=audio0", "-device", "virtio-sound-pci,audiodev=audio0,addr=07.0,streams=1"]);
        arguments.AddRange(["-display", "none", "-vnc", $"127.0.0.1:{display - 5900}", "-qmp", $"tcp:127.0.0.1:{qmp},server=on,wait=off", "-monitor", "none"]);
        if (arm)
        {
            arguments.AddRange(
            [
                "-serial", "file:guest-boot.log", "-serial", "null", "-serial", "null", "-serial", "null",
                "-append", $"console=ttyAMA0 earlycon=pl011,0x9000000 loglevel=4 printk.devkmsg=on audit=0 panic=-1 8250.nr_uarts=4 video=virtio-fb:{machine.ScreenWidth}x{machine.ScreenHeight}@60 androidboot.lcd_density=213 androidboot.hardware.gltransport=virtio-gpu-pipe binder.impl=rust cma=0 firmware_class.path=/vendor/etc/ loop.max_part=7 init=/init bootconfig"
            ]);
        }
        else
        {
            arguments.AddRange(
            [
                "-chardev", $"socket,id=console,host=127.0.0.1,port={console},server=on,wait=off,logfile=guest-boot.log", "-serial", "chardev:console",
                "-append", "console=ttyS0 loglevel=4 printk.devkmsg=on audit=0 panic=-1 8250.nr_uarts=1 binder.impl=rust cma=0 firmware_class.path=/vendor/etc/ loop.max_part=7 init=/init bootconfig"
            ]);
        }
        // Android 17's vendor services open console ports up to hvc19; a missing port makes them abort.
        for (var n = 0; n < (arm ? 16 : 30); n++) arguments.AddRange(["-chardev", $"null,id=hvc{n}", "-device", $"virtconsole,chardev=hvc{n}"]);
        return arguments;
    }

    public async Task StartAsync(Settings settings, CancellationToken token, SessionState? resume = null)
    {
        Trace.WriteLine($"AndroidGuestRuntime.StartAsync enter: {machine.Id} in {machine.Folder}, settings cpus={settings.CpuCount}, memoryMb={settings.MemoryMb}, resume={resume != null}");
        var startWatch = Stopwatch.StartNew();
        CpuCount = Math.Clamp(settings.CpuCount, 1, 8);
        MemoryMb = Math.Max(4096, settings.MemoryMb);
        var arm = machine.Architecture == "aarch64";
        // The pinned image includes ANGLE/Pastel (SwiftShader), but no Mesa EGL driver.
        // A VirGL device alone makes SurfaceFlinger crash, so retain software graphics.
        if (!arm && settings.UseSharedGpu) _gpuFallback = Loc.Text("this Android image has no Mesa/VirGL guest driver");
        var ports = new HashSet<int>();
        while (ports.Count < 4) { var port = Port(); if (port >= 5900) ports.Add(port); }
        var selected = ports.ToArray();
        var qmpPort = selected[0]; _displayPort = selected[2];
        _shell = new AndroidAdbShell(selected[1]);
        // x86-64 has no boot-time helper in its ramdisk: its network is brought up through the serial console.
        await using var console = arm ? null : new AndroidSerialConsole(selected[3]);
        var sound = settings.PlaySound;
        var soundFallback = false;
        var speed = Emulated ? Loc.Text(" (CPU emulation)") : "";
        using var boot = CancellationTokenSource.CreateLinkedTokenSource(token);
        boot.CancelAfter(TimeSpan.FromMinutes(45));
        try
        {
            progress(Emulated ? Loc.Format("Booting {0} under CPU emulation; first start can take several minutes…", _image.Label) : Loc.Format("Booting {0}…", _image.Label));
            while (true)
            {
                var info = new ProcessStartInfo(Path.Combine(BundledQemu.DirectoryPath, arm ? "qemu-system-aarch64.exe" : "qemu-system-x86_64.exe"))
                { WorkingDirectory = machine.Folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                foreach (var arg in Arguments(machine, CpuCount, MemoryMb, qmpPort, selected[1], _displayPort, selected[3], accelerator, sound))
                    info.ArgumentList.Add(arg);
                _process = Process.Start(info) ?? throw new IOException(Loc.Text("Android's QEMU could not start."));
                Trace.WriteLine($"AndroidGuestRuntime.StartAsync: {machine.Id} QEMU started, pid {_process.Id}");
                _errors = SaveErrorsAsync(_process);
                await Task.Delay(1000, boot.Token);
                if (!_process.HasExited) break;

                await _errors;
                var log = Path.Combine(machine.Folder, "qemu.log");
                var reason = QemuLog.LastLine(log);
                if (!sound || !QemuAudio.IsDirectSoundStartupFailure(reason))
                    throw new IOException(Loc.Format("Android's QEMU stopped with code {0}. {1} See {2}.", _process.ExitCode, reason, log));
                Trace.TraceWarning($"AndroidGuestRuntime.StartAsync: {machine.Id} retrying without sound: {reason}");
                sound = false;
                soundFallback = true;
                progress(QemuAudio.RetryingWithoutSound);
                _process.Dispose();
                _process = null;
            }
            await _qmp.ConnectAsync(qmpPort, boot.Token);
            Trace.WriteLine($"AndroidGuestRuntime.StartAsync: {machine.Id} QMP connected; waiting for sys.boot_completed");
            var watch = Stopwatch.StartNew();
            var probes = 0;
            var probeFailures = 0;
            while (true)
            {
                if (_process.HasExited)
                {
                    Trace.TraceError($"AndroidGuestRuntime.StartAsync: {machine.Id} QEMU exited with code {_process.ExitCode} after {watch.Elapsed.TotalSeconds:0}s of booting; see qemu.log");
                    await _errors;
                    throw new IOException(Loc.Format("Android's QEMU stopped. See {0}", Path.Combine(machine.Folder, "qemu.log")));
                }
                var bootLog = Path.Combine(machine.Folder, "guest-boot.log");
                if (File.Exists(bootLog))
                {
                    using var file = new FileStream(bootLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    file.Seek(Math.Max(0, file.Length - 65536), SeekOrigin.Begin);
                    using var reader = new StreamReader(file);
                    if ((await reader.ReadToEndAsync(boot.Token)).Contains("InitFatalReboot", StringComparison.Ordinal))
                    {
                        Trace.TraceError($"AndroidGuestRuntime.StartAsync: {machine.Id} boot log shows InitFatalReboot; the boot image didn't mount ({bootLog})");
                        throw new IOException(Loc.Format("Android could not mount its boot image. See {0}", bootLog));
                    }
                }
                if (console != null && !await console.TrySetupAsync(boot.Token))
                {
                    progress(Loc.Format("Starting {0}… {1:m\\:ss}{2}", _image.Label, watch.Elapsed, speed));
                    await Task.Delay(1000, boot.Token);
                    continue;
                }
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(boot.Token);
                probe.CancelAfter(TimeSpan.FromSeconds(5));
                probes++;
                try
                {
                    var result = await _shell.ExecuteAsync("getprop sys.boot_completed", probe.Token);
                    if (result.TrimStart().StartsWith("1\n", StringComparison.Ordinal)) break;
                }
                catch (Exception ex) when (ex is IOException or SocketException || ex is OperationCanceledException && !boot.IsCancellationRequested) { }
                progress(Loc.Format("Starting {0}… {1:m\\:ss}{2}", _image.Label, watch.Elapsed, speed));
                await Task.Delay(2000, boot.Token);
            }
            Trace.WriteLine($"AndroidGuestRuntime.StartAsync: {machine.Id} boot completed after {watch.Elapsed.TotalSeconds:0}s ({probes} probes, {probeFailures} unreachable)");
            // Prepared userdebug images permit root for the guest-only file and shell tools.
            try { await _shell.RootAsync(boot.Token); }
            catch (IOException ex) { Trace.TraceWarning($"AndroidGuestRuntime.StartAsync: {machine.Id} adb root unavailable: {ex.Message}"); }
            for (var attempt = 0; attempt < 10; attempt++)
            {
                try { await _shell.ExecuteAsync("mkdir -p /data/local/tmp/personabot", boot.Token); break; }
                catch (Exception ex) when ((ex is IOException or SocketException) && attempt < 9)
                {
                    Trace.TraceWarning($"AndroidGuestRuntime.StartAsync: {machine.Id} creating the work folder failed (attempt {attempt + 1}/10): {ex.Message}");
                    await Task.Delay(500, boot.Token);
                }
            }
            progress(Loc.Text("Android finished booting; opening its home screen…"));
            await _shell.ExecuteAsync("wm dismiss-keyguard; am start -a android.intent.action.MAIN -c android.intent.category.HOME", boot.Token);
            Trace.WriteLine($"AndroidGuestRuntime.StartAsync: {machine.Id} home screen requested; waiting for the boot animation to stop");
            while (!(await _shell.ExecuteAsync("getprop init.svc.bootanim", boot.Token)).TrimStart().StartsWith("stopped", StringComparison.Ordinal))
                await Task.Delay(1000, boot.Token);
            await Task.Delay(1500, boot.Token);
            Trace.WriteLine($"AndroidGuestRuntime.StartAsync: {machine.Id} boot animation stopped; connecting the framebuffer on port {_displayPort}");
            _screenshots = CreateFramebuffer();
            await _screenshots.ConnectAsync(_displayPort, boot.Token);
            var png = await CaptureAsync(boot.Token);
            var size = WindowsPlatform.PngSize(png);
            ScreenBounds = new(0, 0, size.Width, size.Height);
            Trace.WriteLine($"AndroidGuestRuntime.StartAsync: {machine.Id} screen is {size.Width}x{size.Height}; writing guest-gpu.log");
            var graphics = await _shell.ExecuteAsync("getprop ro.hardware.egl; getprop ro.hardware.vulkan; dumpsys SurfaceFlinger | grep -i GLES", boot.Token);
            await File.WriteAllTextAsync(Path.Combine(machine.Folder, "guest-gpu.log"), graphics, boot.Token);
            var audio = await _shell.ExecuteAsync("cat /proc/asound/cards; dumpsys media.audio_flinger | grep -E 'Output thread|HAL format|Standby' | head -12", boot.Token);
            await File.WriteAllTextAsync(Path.Combine(machine.Folder, "guest-sound.log"), audio, boot.Token);
            _soundStatus = soundFallback ? QemuAudio.Unavailable : !sound ? Loc.Text("Sound off")
                : audio.Contains("virtio", StringComparison.OrdinalIgnoreCase) ? Loc.Text("Sound · VirtIO") : Loc.Text("Sound unavailable (see guest-sound.log)");
            DisplayReady?.Invoke();
            Trace.WriteLine($"AndroidGuestRuntime.StartAsync exit: {machine.Id} ready after {startWatch.Elapsed.TotalSeconds:0}s");
        }
        catch (Exception ex)
        {
            Trace.TraceError($"AndroidGuestRuntime.StartAsync: {machine.Id} failed after {startWatch.Elapsed.TotalSeconds:0}s ({ex.GetType().Name}: {ex.Message}); shutting it down");
            await DisposeAsync();
            throw;
        }
    }

    private async Task SaveErrorsAsync(Process process)
    {
        Trace.WriteLine($"AndroidGuestRuntime.SaveErrorsAsync enter: {machine.Id} capturing QEMU stderr");
        var errors = await process.StandardError.ReadToEndAsync();
        await File.WriteAllTextAsync(Path.Combine(machine.Folder, "qemu.log"), errors);
        Trace.WriteLine($"AndroidGuestRuntime.SaveErrorsAsync exit: {machine.Id} wrote {errors.Length} chars to qemu.log");
    }

    public async Task<byte[]> CaptureAsync(CancellationToken token)
    {
        if (_screenshots == null)
        {
            Trace.TraceWarning($"AndroidGuestRuntime.CaptureAsync: {machine.Id} display isn't ready");
            throw new IOException(Loc.Text("Android's display is not ready."));
        }
        await _capture.WaitAsync(token);
        try { return await _screenshots.CaptureAsync(token); }
        finally { _capture.Release(); }
    }

    public async IAsyncEnumerable<GuestDisplayFrame> StreamDisplayAsync([EnumeratorCancellation] CancellationToken token)
    {
        Trace.WriteLine($"AndroidGuestRuntime.StreamDisplayAsync enter: {machine.Id} on port {_displayPort}");
        await using var display = CreateFramebuffer();
        await display.ConnectAsync(_displayPort, token);
        var incremental = false;
        while (!token.IsCancellationRequested) { yield return await display.ReadFrameAsync(incremental, token); incremental = true; }
        Trace.WriteLine($"AndroidGuestRuntime.StreamDisplayAsync exit: {machine.Id} stream cancelled");
    }

    public IGuestInput CreateInput()
    {
        Trace.WriteLine($"AndroidGuestRuntime.CreateInput: {machine.Id} input over adb, screen {ScreenBounds.Width}x{ScreenBounds.Height}");
        return new AndroidGuestInput(Shell, () => ScreenBounds);
    }
    public Task SuspendAsync(string tag, CancellationToken token) => throw new NotSupportedException(Loc.Text("Android RAM checkpoints are not available."));
    public Task ResumeAsync() => Task.CompletedTask;
    public Task DeleteCheckpointAsync(string tag) => throw new NotSupportedException();
    public Task RestoreCheckpointAsync(string tag, CancellationToken token) => throw new NotSupportedException();
    public Task<IReadOnlyList<GuestCheckpoint>> ListCheckpointsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<GuestCheckpoint>>([]);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        Trace.WriteLine($"AndroidGuestRuntime.DisposeAsync enter: {machine.Id}, running={_process?.HasExited == false}");
        var watch = Stopwatch.StartNew();
        try
        {
            if (_process is { HasExited: false })
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await Shell.ExecuteAsync("sync; reboot -p", limit.Token); await _process.WaitForExitAsync(limit.Token); }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                {
                    Trace.TraceWarning($"AndroidGuestRuntime.DisposeAsync: {machine.Id} clean power-off failed: {ex.GetType().Name}: {ex.Message}");
                }
                if (!_process.HasExited)
                {
                    Trace.TraceWarning($"AndroidGuestRuntime.DisposeAsync: {machine.Id} still running after {watch.Elapsed.TotalSeconds:0}s; killing QEMU pid {_process.Id}");
                    _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync();
                }
            }
        }
        finally
        {
            if (_screenshots != null) await _screenshots.DisposeAsync();
            await _qmp.DisposeAsync();
            if (_errors != null) await _errors;
            _process?.Dispose();
            Trace.WriteLine($"AndroidGuestRuntime.DisposeAsync exit: {machine.Id} stopped after {watch.Elapsed.TotalSeconds:0.0}s");
        }
    }

    private static int Port()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
