using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>The API key, protected with DPAPI for the current Windows user.</summary>
public sealed class DpapiKeyStore : IKeyStore
{
    public string Protect(string plain)
    {
        ArgumentNullException.ThrowIfNull(plain);
        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));
    }

    public string Unprotect(string protectedValue)
    {
        ArgumentNullException.ThrowIfNull(protectedValue);
        return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedValue), null, DataProtectionScope.CurrentUser));
    }
}

/// <summary>PersonaBot on Windows: Tiny Core Linux in QEMU, with the QEMU path and VM size in the wizard.</summary>
public sealed class WindowsPlatform : IPersonaBotPlatform
{
    private bool _restartVm;
    public WindowsPlatform(bool restartVm = false) => _restartVm = restartVm;
    private TextBox _qemu = new();
    private NumericUpDown _cpus = new() { Minimum = 1, Maximum = 256 };
    private NumericUpDown _ram = new() { Minimum = 1024, Maximum = 131072, Increment = 1024 };
    private NumericUpDown _disk = new() { Minimum = 4, Maximum = 512 };

    public string HostName => "Windows";

    public GuestProfile Profile => GuestProfile.QemuTinyCore;

    public string ApiKeyHint => "API key (encrypted for your Windows account)";

    public bool PreferCompactLayout => false;

    private Action<string>? _status;

    /// <summary>The original install is Tiny Core (VmImage); Debian and Ubuntu machines come from their cloud images (CloudInstaller).</summary>
    public Task PrepareAsync(Settings settings, Machine machine, Action<string> status, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(status);
        _status = status;
        return machine.IsOriginal ? VmImage.PrepareAsync(settings, status, token) : CloudInstaller.PrepareAsync(machine, settings, status, token);
    }

    public GuestProfile ProfileFor(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        return machine.IsOriginal ? GuestProfile.QemuTinyCore
            : GuestProfile.ForCloudMachine(machine.Name, machine.ArchitectureName, "Windows", emulated: !HasHypervisor || machine.Architecture != MachineCatalog.HostArchitecture);
    }

    public IGuestRuntime CreateRuntime(Settings settings, Machine machine)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(machine);
        if (CannotRun(machine) is { } reason) throw new InvalidOperationException(reason);
        if (!machine.IsOriginal) return new CloudRuntime(machine, text => _status?.Invoke(text));
        var runtime = new QemuRuntime(machine.Folder, _restartVm, machine.Resolution);
        _restartVm = false;
        return runtime;
    }

    public (string Distribution, string Architecture, string Name) OriginalMachine => ("tinycore-17", "x86_64", "Tiny Core 17.1 · x86-64");

    /// <summary>The Tiny Core install, and Debian and Ubuntu machines on x86-64 or ARM64 when QEMU has the program (and, for ARM64, the UEFI firmware).</summary>
    public string? CannotRun(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (machine.IsOriginal) return machine.Distribution == "tinycore-17" ? null : $"{machine.Name} isn't a Windows install.";
        if (CloudImages.For(machine) == null) return $"{machine.Name} can't be installed on Windows.";
        var qemuPath = Settings.Load().QemuPath;
        var qemu = CloudRuntime.QemuFor(qemuPath, machine.Architecture);
        if (!File.Exists(qemu)) return $"QEMU's {Path.GetFileName(qemu)} isn't installed beside {qemuPath}.";
        if (machine.Architecture == "aarch64")
        {
            try { CloudRuntime.FirmwareDirectory(qemuPath); }
            catch (FileNotFoundException ex) { return ex.Message; }
        }
        return null;
    }

    /// <summary>Not yet detected: Windows guests run in software emulation (TCG) until WHPX support lands (DISTROS.md phase 3).</summary>
    public bool HasHypervisor => false;

    public bool SupportsResolutions => true;

    public bool IsInstalled(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        return machine.IsOriginal ? File.Exists(Path.Combine(machine.Folder, "ready.txt")) : CloudInstaller.IsInstalled(machine);
    }

    public async Task AfterStartAsync(IGuestRuntime runtime, Settings settings, Action<string> status, CancellationToken token)
    {
        if (runtime is CloudRuntime cloud)
        {
            await AfterCloudStartAsync(cloud, status, token);
            return;
        }
        if (runtime is not QemuRuntime vm)
        {
            throw new ArgumentException("The Windows platform runs only its QEMU guests.", nameof(runtime));
        }
        var asked = vm.Resolution;
        await GuestDesktop.EnsureAsync(vm.Shell, status, token, asked);
        // VESA offers only the modes the virtual graphics card's BIOS lists; check what X really chose.
        var (width, height) = PngSize(await vm.CaptureAsync(token));
        if (width != asked.Width || height != asked.Height)
        {
            vm.AdoptScreenSize(width, height);
            status($"The desktop started at {width} × {height}: {asked} isn't available on this machine's display.");
        }
        if (!vm.Restored)
        {
            await GuestBrowser.EnsureAsync(vm.Shell, status, token);
        }
    }

    public Control CreateMachineSettings(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _qemu = new TextBox();
        _cpus = new NumericUpDown { Minimum = 1, Maximum = 256 };
        _ram = new NumericUpDown { Minimum = 1024, Maximum = 131072, Increment = 1024 };
        _disk = new NumericUpDown { Minimum = 4, Maximum = 512 };
        _qemu.Text = settings.QemuPath;
        _cpus.Value = settings.CpuCount;
        _ram.Value = settings.MemoryMb;
        _disk.Value = settings.DiskGb;
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Label("QEMU executable")); panel.Children.Add(_qemu);
        panel.Children.Add(Label("Virtual CPUs")); panel.Children.Add(_cpus);
        panel.Children.Add(Label("RAM · MB")); panel.Children.Add(_ram);
        panel.Children.Add(Label("Persistent disk · GB")); panel.Children.Add(_disk);
        panel.Children.Add(new TextBlock { Text = "Desktop size is set per machine in the VM window · software emulation · no Hyper-V changes. Setup downloads Linux and Firefox. No shared Windows folders or host tools. Standard VM networking supports public and local development sites.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray });
        return panel;
    }

    public void ApplyMachineSettings(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.QemuPath = _qemu.Text?.Trim() ?? "";
        settings.CpuCount = (int)(_cpus.Value ?? 2);
        settings.MemoryMb = (int)(_ram.Value ?? 4096);
        settings.DiskGb = (int)(_disk.Value ?? 10);
        ValidateMachine(settings);
    }

    public void ValidateMachine(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!File.Exists(settings.QemuPath) || !Path.GetFileName(settings.QemuPath).Equals("qemu-system-x86_64.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Choose the installed qemu-system-x86_64.exe executable.");
        }
        if (settings.CpuCount < 1 || settings.CpuCount > 256 || settings.MemoryMb < 1024 || settings.MemoryMb > 131072 || settings.DiskGb < 4 || settings.DiskGb > 512)
        {
            throw new ArgumentException("Use 1–256 CPUs, 1024–131072 MB RAM and 4–512 GB disk.");
        }
    }

    /// <summary>
    /// A Debian or Ubuntu machine is ready when Firefox shows on its desktop. The virtio GPU starts at the
    /// machine's size; if the guest came up at another, the app follows the real one.
    /// </summary>
    private static async Task AfterCloudStartAsync(CloudRuntime cloud, Action<string> status, CancellationToken token)
    {
        status("Checking the desktop and Firefox…");
        var check = await cloud.Shell.ExecuteAsync("test -f /opt/waiter/provisioned && xdotool search --onlyvisible --class firefox >/dev/null", token);
        if (!check.TrimEnd().EndsWith("Exit code: 0", StringComparison.Ordinal)) throw new IOException("The desktop isn't ready: " + check.Trim());
        var asked = new GuestResolution(cloud.ScreenBounds.Width, cloud.ScreenBounds.Height);
        var mode = $"{asked.Width}x{asked.Height}";
        await cloud.Shell.ExecuteAsync($"output=$(xrandr --query | awk '/ connected/{{print $1; exit}}'); test -n \"$output\" && xrandr --output \"$output\" --mode {mode}", token);
        var (width, height) = PngSize(await cloud.CaptureAsync(token));
        if (width != asked.Width || height != asked.Height)
        {
            cloud.AdoptScreenSize(width, height);
            status($"The desktop started at {width} × {height}: {asked} isn't available on this machine's display.");
        }
    }

    /// <summary>A PNG's width and height, from its IHDR chunk.</summary>
    public static (int Width, int Height) PngSize(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (png.Length < 24 || png[0] != 0x89 || png[1] != (byte)'P' || png[12] != (byte)'I' || png[13] != (byte)'H') throw new IOException("The desktop capture isn't a PNG image.");
        return (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
    }

    public string MachineSummary(IGuestRuntime runtime) => $"{runtime.CpuCount} CPUs · {runtime.ScreenBounds.Width} × {runtime.ScreenBounds.Height}";

    private static TextBlock Label(string text) => new() { Text = text, FontSize = 14, Margin = new Thickness(0, 8, 0, 3), Foreground = Brushes.LightGray };
}
