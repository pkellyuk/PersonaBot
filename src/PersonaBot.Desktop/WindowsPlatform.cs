using System.Runtime.InteropServices;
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
        System.Diagnostics.Trace.WriteLine("DpapiKeyStore.Protect: encrypting a value for the current Windows user");
        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));
    }

    public string Unprotect(string protectedValue)
    {
        ArgumentNullException.ThrowIfNull(protectedValue);
        System.Diagnostics.Trace.WriteLine("DpapiKeyStore.Unprotect: decrypting a stored value for the current Windows user");
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedValue), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            System.Diagnostics.Trace.TraceWarning($"DpapiKeyStore.Unprotect: couldn't decrypt the stored value: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }
}

/// <summary>
/// PersonaBot on Windows: Debian and Ubuntu machines (and an existing Tiny Core install) in QEMU, with the
/// Windows Hypervisor Platform when it is switched on, else software emulation.
/// </summary>
public sealed class WindowsPlatform : IPersonaBotPlatform
{
    private const string StorePackageFamilyName = "PersonaBot.PersonaBot_2ehhzjss5t47j";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFamilyName(ref uint length, [Out] StringBuilder packageFamilyName);

    public RecommendedProvider? InitialSetupProvider
    {
        get
        {
            var familyName = new StringBuilder(65); // PACKAGE_FAMILY_NAME_MAX_LENGTH plus the null terminator.
            var length = (uint)familyName.Capacity;
            return GetCurrentPackageFamilyName(ref length, familyName) == 0 && familyName.ToString() == StorePackageFamilyName
                ? RecommendedProviders.DeepSeekFlash with { BaseUrl = "https://api.deepseek.com/v1" }
                : null;
        }
    }

    public bool SupportsHealthCheck => MachineCatalog.HostArchitecture == "x86_64";

    public Task<HealthCheckResult> CheckHealthAsync(Settings settings, Machine machine, Action<string> status, CancellationToken token) =>
        VmHealthCheck.RunAsync(settings, machine, status, token);
    private bool _restartVm;
    public WindowsPlatform(bool restartVm = false) => _restartVm = restartVm;
    private NumericUpDown _cpus = new() { Minimum = 1, Maximum = 256 };
    private NumericUpDown _ram = new() { Minimum = 1024, Maximum = 131072, Increment = 1024 };
    private NumericUpDown _disk = new() { Minimum = 4, Maximum = 512 };
    private CheckBox _useHypervisor = new();
    private CheckBox _useSharedGpu = new();
    private CheckBox _playSound = new();

    /// <summary>The accelerator each machine was last started with, so its bots are told the truth about its speed.</summary>
    private readonly Dictionary<string, string> _accelerators = [];

    public string HostName => "Windows";

    public bool SupportsRescue(Machine machine) => MachineCatalog.HostArchitecture == "x86_64" && RescueVm.Supports(machine);

    public Task<RescueResult> RescueAsync(Machine machine, Settings settings, bool repair, Action<string> status, CancellationToken token) =>
        RescueVm.RunAsync(machine, settings, repair, status, token);

    public Task ApplyRescueAsync(Machine machine, Settings settings, RescueResult result, CancellationToken token) =>
        RecoveryDiskSwap.ApplyAsync(machine, settings, result, token);

    public GuestProfile Profile => GuestProfile.QemuTinyCore;

    public string ApiKeyHint => Loc.Text("API key (encrypted for your Windows account)");

    public bool PreferCompactLayout => false;

    private Action<string>? _status;

    /// <summary>The original install is Tiny Core (VmImage); Debian and Ubuntu machines come from their cloud images (CloudInstaller).</summary>
    public Task PrepareAsync(Settings settings, Machine machine, Action<string> status, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(status);
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.PrepareAsync enter: {machine.Id} ({machine.Distribution}, {machine.Architecture}, original={machine.IsOriginal})");
        BundledQemu.Validate();
        _status = status;
        if (AndroidGuestInstaller.IsAndroid(machine.Distribution))
        {
            System.Diagnostics.Trace.WriteLine($"WindowsPlatform.PrepareAsync exit: {machine.Id} prepared by the Android installer");
            return AndroidGuestInstaller.PrepareAsync(machine, settings, status, token);
        }
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.PrepareAsync exit: {machine.Id} prepared by {(machine.IsOriginal ? "VmImage" : "CloudInstaller")}");
        return machine.IsOriginal ? VmImage.PrepareAsync(settings, status, token) : CloudInstaller.PrepareAsync(machine, settings, status, token);
    }

    public GuestProfile ProfileFor(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        // What the machine is really running with when it has started (after any fallback); else what CreateRuntime would choose.
        var emulated = _accelerators.TryGetValue(machine.Id, out var running)
            ? running != QemuAcceleration.Whpx
            : !UsesHypervisor(Settings.Load()) || machine.Architecture != MachineCatalog.HostArchitecture;
        if (AndroidGuestInstaller.For(machine) is { } android)
            return android.Architecture == "aarch64" ? GuestProfile.AndroidGuest : GuestProfile.ForAndroidMachine(android.Release, machine.ArchitectureName, emulated);
        return machine.IsOriginal ? (emulated ? GuestProfile.QemuTinyCore : GuestProfile.QemuTinyCoreHypervisor)
            : GuestProfile.ForCloudMachine(machine.Name, machine.ArchitectureName, "Windows", emulated, machine.DesktopUser);
    }

    public IGuestRuntime CreateRuntime(Settings settings, Machine machine)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(machine);
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.CreateRuntime enter: {machine.Id} ({machine.Distribution}, {machine.Architecture}, original={machine.IsOriginal}, useHypervisor={settings.UseHypervisor}, hasHypervisor={HasHypervisor})");
        if (CannotRun(machine) is { } reason)
        {
            System.Diagnostics.Trace.TraceWarning($"WindowsPlatform.CreateRuntime: {machine.Id} can't run: {reason}");
            throw new InvalidOperationException(reason);
        }
        var accelerator = QemuAcceleration.Choose(machine.Architecture, MachineCatalog.HostArchitecture, HasHypervisor, settings.UseHypervisor);
        if (AndroidGuestInstaller.IsAndroid(machine.Distribution))
        {
            System.Diagnostics.Trace.WriteLine($"WindowsPlatform.CreateRuntime exit: {machine.Id} as an Android guest");
            _accelerators[machine.Id] = accelerator;
            return new AndroidGuestRuntime(machine, text => _status?.Invoke(text), accelerator);
        }
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.CreateRuntime: {machine.Id} with {accelerator}");
        _accelerators[machine.Id] = accelerator;
        if (!machine.IsOriginal)
        {
            System.Diagnostics.Trace.WriteLine($"WindowsPlatform.CreateRuntime exit: {machine.Id} as a cloud machine");
            return new CloudRuntime(machine, text => _status?.Invoke(text), accelerator);
        }
        var runtime = new QemuRuntime(machine.Folder, _restartVm, machine.Resolution, accelerator);
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.CreateRuntime exit: {machine.Id} as the Tiny Core install, restart={_restartVm}, resolution {machine.Resolution}");
        _restartVm = false;
        return runtime;
    }

    public (string Distribution, string Architecture, string Name) OriginalMachine => ("tinycore-17", "x86_64", "Tiny Core 17.1 · x86-64");

    /// <summary>The Tiny Core install, and Debian and Ubuntu machines on x86-64 or ARM64 when QEMU has the program (and, for ARM64, the UEFI firmware).</summary>
    public string? CannotRun(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (machine.IsOriginal)
        {
            if (machine.Distribution != "tinycore-17") System.Diagnostics.Trace.WriteLine($"WindowsPlatform.CannotRun: {machine.Id} is an original install of {machine.Distribution}, not tinycore-17");
            return machine.Distribution == "tinycore-17" ? null : Loc.Format("{0} isn't a Windows install.", machine.Name);
        }
        if (AndroidGuestInstaller.IsAndroid(machine.Distribution) && AndroidGuestInstaller.For(machine) == null)
        {
            System.Diagnostics.Trace.WriteLine($"WindowsPlatform.CannotRun: {machine.Id} is Android on {machine.Architecture}, not aarch64");
            return Loc.Text("This Android release has no image for the selected architecture.");
        }
        if (!AndroidGuestInstaller.IsAndroid(machine.Distribution) && CloudImages.For(machine) == null)
        {
            if (machine.Distribution.StartsWith("android-", StringComparison.Ordinal))
                return Loc.Text("This build supports Android 16 ARM64 only. This saved Android guest needs a compatible runtime; its disk has been kept.");
            System.Diagnostics.Trace.WriteLine($"WindowsPlatform.CannotRun: {machine.Id} has no cloud image for {machine.Distribution} {machine.Architecture}");
            return Loc.Format("{0} can't be installed on Windows.", machine.Name);
        }
        var qemuPath = BundledQemu.ExecutablePath;
        var qemu = CloudRuntime.QemuFor(qemuPath, machine.Architecture);
        if (!File.Exists(qemu))
        {
            System.Diagnostics.Trace.WriteLine($"WindowsPlatform.CannotRun: {machine.Id} needs {qemu}, which is missing");
            return Loc.Format("PersonaBot's bundled {0} is missing. Restore the complete app folder.", Path.GetFileName(qemu));
        }
        if (machine.Architecture == "aarch64")
        {
            try { CloudRuntime.FirmwareDirectory(qemuPath); }
            catch (FileNotFoundException ex)
            {
                System.Diagnostics.Trace.WriteLine($"WindowsPlatform.CannotRun: {machine.Id} has no ARM64 UEFI firmware: {ex.Message}");
                return ex.Message;
            }
        }
        return null;
    }

    /// <summary>The Windows Hypervisor Platform, detected with its own API; false after QEMU failed with it this session.</summary>
    public bool HasHypervisor => WindowsHypervisor.IsAvailable;

    public bool UsesHypervisor(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return HasHypervisor && settings.UseHypervisor;
    }

    public string? HypervisorName => WindowsHypervisor.Name;

    public bool CanChooseVmFolder => true;

    // One helper for all machine tabs (each tab has its own WindowsPlatform): it holds the models on the GPU.
    private static readonly Lazy<VisionClient?> SharedTagger = new(VisionClient.TryCreate);

    /// <summary>The personabot-vision helper with its models, when they ship with the app.</summary>
    public IScreenTagger? ScreenTagger => SharedTagger.Value;

    // One voice for the whole app: the personabot-voice helper, its models downloaded when voice is turned on.
    private static readonly Lazy<VoiceClient?> SharedVoice = new(VoiceClient.TryCreate);

    /// <summary>The personabot-voice helper, when it ships with the app.</summary>
    public IVoice? Voice => SharedVoice.Value;

    public string? HypervisorAdvice => WindowsHypervisor.Failure is { } failure
        ? Loc.Format("QEMU couldn't use the {0} ({1}), so machines use software emulation until PersonaBot restarts.", WindowsHypervisor.Name, failure)
        : WindowsHypervisor.IsPresent ? null : WindowsHypervisor.Advice;

    /// <summary>Debian and Ubuntu cloud images, on either architecture (ARM64 is emulated on a PC).</summary>
    public bool CanInstall(CatalogueEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.Offered) return false;
        var candidate = new Machine { Id = "candidate", Name = entry.Name, Distribution = entry.Distribution, Architecture = entry.Architecture, Folder = Settings.VmDirectory };
        return CloudImages.For(candidate) != null || AndroidGuestInstaller.For(entry.Distribution, entry.Architecture) != null;
    }

    public bool SupportsResolutions => true;

    public bool IsInstalled(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (AndroidGuestInstaller.IsAndroid(machine.Distribution)) return AndroidGuestInstaller.IsInstalled(machine);
        return machine.IsOriginal ? File.Exists(Path.Combine(machine.Folder, "ready.txt")) : CloudInstaller.IsInstalled(machine);
    }

    public async Task AfterStartAsync(IGuestRuntime runtime, Settings settings, Action<string> status, CancellationToken token)
    {
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.AfterStartAsync enter: {runtime?.GetType().Name ?? "null"}");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        if (runtime is AndroidGuestRuntime)
        {
            System.Diagnostics.Trace.WriteLine($"WindowsPlatform.AfterStartAsync exit: Android ready, graphics {runtime.GraphicsStatus}");
            status(Loc.Format("Android is ready · {0}", runtime.GraphicsStatus));
            return;
        }
        if (runtime is CloudRuntime cloud)
        {
            await AfterCloudStartAsync(cloud, status, token);
            System.Diagnostics.Trace.WriteLine($"WindowsPlatform.AfterStartAsync exit: {cloud.MachineId} checked after {watch.ElapsedMilliseconds}ms");
            return;
        }
        if (runtime is not QemuRuntime vm)
        {
            System.Diagnostics.Trace.TraceError($"WindowsPlatform.AfterStartAsync: unexpected runtime {runtime?.GetType().Name ?? "null"}");
            throw new ArgumentException("The Windows platform runs only its QEMU guests.", nameof(runtime));
        }
        _accelerators[Machine.OriginalId] = vm.Accelerator;
        if (settings.UseSharedGpu) status(Loc.Text("Tiny Core uses basic graphics. Shared GPU acceleration is available for Debian and Ubuntu machines."));
        if (vm.AcceleratorFallback is { } fallback)
        {
            System.Diagnostics.Trace.TraceWarning($"WindowsPlatform.AfterStartAsync: Tiny Core fell back from the hypervisor: {fallback}");
            WindowsHypervisor.MarkFailed(fallback);
            status(Loc.Format("The {0} didn't work for this machine ({1}); using software emulation.", WindowsHypervisor.Name, fallback));
        }
        var asked = vm.Resolution;
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.AfterStartAsync: Tiny Core on {vm.Accelerator}, ensuring the desktop at {asked}");
        await GuestDesktop.EnsureAsync(vm.Shell, status, token, asked);
        // VESA offers only the modes the virtual graphics card's BIOS lists; check what X really chose.
        var (width, height) = PngSize(await vm.CaptureAsync(token));
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.AfterStartAsync: Tiny Core desktop is {width}x{height} (asked {asked.Width}x{asked.Height})");
        if (width != asked.Width || height != asked.Height)
        {
            System.Diagnostics.Trace.TraceWarning($"WindowsPlatform.AfterStartAsync: adopting {width}x{height} instead of {asked.Width}x{asked.Height}");
            vm.AdoptScreenSize(width, height);
            status(Loc.Format("The desktop started at {0} × {1}: {2} isn't available on this machine's display.", width, height, asked));
        }
        if (!vm.Restored)
        {
            System.Diagnostics.Trace.WriteLine("WindowsPlatform.AfterStartAsync: fresh boot, ensuring the browser");
            await GuestBrowser.EnsureAsync(vm.Shell, status, token);
        }
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.AfterStartAsync exit: Tiny Core ready after {watch.ElapsedMilliseconds}ms, restored={vm.Restored}");
    }

    public Control CreateMachineSettings(Settings settings, Machine? machine = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.CreateMachineSettings: cpus={settings.CpuCount}, ramMb={settings.MemoryMb}, diskGb={settings.DiskGb}, hypervisor={settings.UseHypervisor}, sharedGpu={settings.UseSharedGpu}, sound={settings.PlaySound}");
        _cpus = new NumericUpDown { Minimum = 1, Maximum = 256 };
        _ram = new NumericUpDown { Minimum = machine?.Distribution.StartsWith("android-", StringComparison.Ordinal) == true ? 4096 : 1024, Maximum = 131072, Increment = 1024 };
        _disk = new NumericUpDown { Minimum = machine == null ? 4 : 8, Maximum = 512, IsEnabled = machine == null || MachineResources.CanGrowDisk(machine) };
        _useHypervisor = new CheckBox { Content = Loc.Format("Use the {0} when it's switched on", WindowsHypervisor.Name), IsChecked = settings.UseHypervisor };
        _useSharedGpu = new CheckBox { Content = Loc.Text("Try shared GPU acceleration (Debian and Ubuntu)"), IsChecked = settings.UseSharedGpu };
        _playSound = new CheckBox { Content = Loc.Text("Play the machine's sound on this PC (Debian and Ubuntu)"), IsChecked = settings.PlaySound };
        _cpus.Value = settings.CpuCount;
        _ram.Value = settings.MemoryMb;
        _disk.Value = settings.DiskGb;
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Label(Loc.Text("Virtual CPUs"))); panel.Children.Add(_cpus);
        panel.Children.Add(Label(Loc.Text("RAM · MB"))); panel.Children.Add(_ram);
        panel.Children.Add(Label(Loc.Text("Persistent disk · GB"))); panel.Children.Add(_disk);
        panel.Children.Add(Label(Loc.Text("Speed"))); panel.Children.Add(_useHypervisor);
        panel.Children.Add(new TextBlock
        {
            Text = WindowsHypervisor.IsPresent
                ? Loc.Format("The {0} is on: x86-64 machines run at close to full speed. ARM64 machines are always emulated on a PC.", WindowsHypervisor.Name)
                : Loc.Format("The {0} is off, so machines run in software emulation (slower, especially the first start). {1}", WindowsHypervisor.Name, WindowsHypervisor.Advice),
            TextWrapping = TextWrapping.Wrap, Foreground = WindowsHypervisor.IsPresent ? Brushes.LightGreen : Brushes.Khaki
        });
        panel.Children.Add(new TextBlock { Text = Loc.Text("The screen size is set per machine in the VM window. Setup downloads Linux and Firefox. No shared Windows folders or host tools. Standard VM networking supports public and local development sites."), TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray });
        panel.Children.Add(Label(Loc.Text("Graphics"))); panel.Children.Add(_useSharedGpu);
        panel.Children.Add(new TextBlock
        {
            Text = Loc.Text("Shares your GPU with Linux while Windows keeps using it, using PersonaBot's bundled QEMU. Applies at the next boot. If the graphics driver cannot support it, uses basic graphics. Tiny Core keeps its existing display and snapshots."),
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray
        });
        panel.Children.Add(Label(Loc.Text("Sound"))); panel.Children.Add(_playSound);
        panel.Children.Add(new TextBlock
        {
            Text = Loc.Text("Sound from Linux, including the bots' Firefox, plays through this PC's speakers. Output only: the machine has no microphone. Applies at the next boot; machines made before sound get it then (internet access needed, and the desktop restarts once)."),
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray
        });
        return panel;
    }

    public void ApplyMachineSettings(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.CpuCount = (int)(_cpus.Value ?? 2);
        settings.MemoryMb = (int)(_ram.Value ?? 4096);
        settings.DiskGb = (int)(_disk.Value ?? 10);
        settings.UseHypervisor = _useHypervisor.IsChecked != false;
        settings.UseSharedGpu = _useSharedGpu.IsChecked == true;
        settings.PlaySound = _playSound.IsChecked == true;
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.ApplyMachineSettings: cpus={settings.CpuCount}, ramMb={settings.MemoryMb}, diskGb={settings.DiskGb}, hypervisor={settings.UseHypervisor}, sharedGpu={settings.UseSharedGpu}, sound={settings.PlaySound}");
        ValidateMachine(settings);
    }

    public void ValidateMachine(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        BundledQemu.Validate();
        if (settings.CpuCount < 1 || settings.CpuCount > 256 || settings.MemoryMb < 1024 || settings.MemoryMb > 131072 || settings.DiskGb < 4 || settings.DiskGb > 512)
        {
            System.Diagnostics.Trace.TraceWarning($"WindowsPlatform.ValidateMachine: rejected cpus={settings.CpuCount}, ramMb={settings.MemoryMb}, diskGb={settings.DiskGb}");
            throw new ArgumentException(Loc.Text("Use 1–256 CPUs, 1024–131072 MB RAM and 4–512 GB disk."));
        }
    }

    /// <summary>
    /// A Debian or Ubuntu machine is ready when its desktop answers. The virtio GPU starts at the
    /// machine's size; if the guest came up at another, the app follows the real one.
    /// </summary>
    private async Task AfterCloudStartAsync(CloudRuntime cloud, Action<string> status, CancellationToken token)
    {
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.AfterCloudStartAsync enter: {cloud.MachineId} on {cloud.Accelerator}, graphics {cloud.GraphicsSummary}");
        _accelerators[cloud.MachineId] = cloud.Accelerator;
        if (cloud.AcceleratorFallback is { } fallback)
        {
            System.Diagnostics.Trace.TraceWarning($"WindowsPlatform.AfterCloudStartAsync: {cloud.MachineId} fell back from the hypervisor: {fallback}");
            WindowsHypervisor.MarkFailed(fallback);
        }
        if (cloud.GraphicsFallback is { } graphicsFallback)
        {
            System.Diagnostics.Trace.TraceWarning($"WindowsPlatform.AfterCloudStartAsync: {cloud.MachineId} graphics fallback: {graphicsFallback}");
            status($"{cloud.GraphicsSummary}: {graphicsFallback}");
        }
        // CloudRuntime handles provisioning and reports Firefox startup separately. Some older
        // guests can have a working desktop without the current provisioning marker.
        status(Loc.Text("Checking the desktop…"));
        var check = await cloud.Shell.ExecuteAsync("xdpyinfo >/dev/null", token);
        if (!check.TrimEnd().EndsWith("Exit code: 0", StringComparison.Ordinal))
        {
            System.Diagnostics.Trace.TraceError($"WindowsPlatform.AfterCloudStartAsync: {cloud.MachineId} desktop isn't ready (X display missing): {check.Trim()}");
            throw new IOException(Loc.Format("The desktop isn't ready: {0}", check.Trim()));
        }
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.AfterCloudStartAsync: {cloud.MachineId} desktop found");
        var asked = new GuestResolution(cloud.ScreenBounds.Width, cloud.ScreenBounds.Height);
        var mode = $"{asked.Width}x{asked.Height}";
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.AfterCloudStartAsync: {cloud.MachineId} setting xrandr mode {mode}");
        await cloud.Shell.ExecuteAsync($"output=$(xrandr --query | awk '/ connected/{{print $1; exit}}'); test -n \"$output\" && xrandr --output \"$output\" --mode {mode}", token);
        var (width, height) = PngSize(await cloud.CaptureAsync(token));
        if (width != asked.Width || height != asked.Height)
        {
            System.Diagnostics.Trace.TraceWarning($"WindowsPlatform.AfterCloudStartAsync: {cloud.MachineId} came up at {width}x{height}, not {mode}; adopting it");
            cloud.AdoptScreenSize(width, height);
            status(Loc.Format("The desktop started at {0} × {1}: {2} isn't available on this machine's display.", width, height, asked));
        }
        System.Diagnostics.Trace.WriteLine($"WindowsPlatform.AfterCloudStartAsync exit: {cloud.MachineId} desktop {width}x{height}");
    }

    /// <summary>A PNG's width and height, from its IHDR chunk.</summary>
    public static (int Width, int Height) PngSize(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (png.Length < 24 || png[0] != 0x89 || png[1] != (byte)'P' || png[12] != (byte)'I' || png[13] != (byte)'H')
        {
            System.Diagnostics.Trace.TraceError($"WindowsPlatform.PngSize: the capture isn't a PNG ({png.Length} bytes)");
            throw new IOException("The desktop capture isn't a PNG image.");
        }
        return (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
    }

    public string MachineSummary(IGuestRuntime runtime) => Loc.Format("{0} CPUs · {1} × {2}{3}", runtime.CpuCount, runtime.ScreenBounds.Width, runtime.ScreenBounds.Height, (runtime is CloudRuntime cloud ? $" · {cloud.GraphicsSummary}" : runtime is AndroidGuestRuntime ? " · " + runtime.GraphicsStatus : ""));

    private static TextBlock Label(string text) => new() { Text = text, FontSize = 14, Margin = new Thickness(0, 8, 0, 3), Foreground = Brushes.LightGray };
}
