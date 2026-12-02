using Avalonia.Controls;
using Avalonia.Media;

namespace PersonaBot.Mac;

public sealed class MacPlatform : IPersonaBotPlatform
{
    private TextBox _qemu = new();
    private NumericUpDown _cpus = new();
    private NumericUpDown _ram = new();
    private NumericUpDown _disk = new();

    public string HostName => "macOS";
    public bool SupportsDetachedChat => true;
    public bool PreferCompactLayout => false;
    public string ApiKeyHint => Loc.Text("API key (stored in your macOS Keychain)");
    public GuestProfile Profile { get; } = new()
    {
        MachineDescription = "macOS displays this conversation. Every tool targets a separate ARM64 Debian 13 VM in QEMU with Apple HVF, IceWM and Firefox ESR at 1280 × 800. No Mac folders, clipboard or host tools are shared. Home folders under /home persist. User-mode NAT reaches public and local development sites within the user's testing scope.",
        AccountStyle = GuestAccountStyle.Debian, DesktopUser = GuestNames.DesktopUser, DesktopHome = GuestNames.DesktopHome, DesktopBrowserProfile = GuestNames.BrowserProfile(GuestNames.DesktopHome),
        PackageHint = "If `sudo` is available, install software with `sudo apt-get update` and `sudo apt-get install -y <package>`; if it is not, ask the operator.",
        ReopenNote = "PersonaBot on Mac reopened and restarted the Linux desktop. Guest files persist, but RAM and earlier browser tabs were not restored. Call cu_begin and inspect a fresh cu_grid before acting."
    };

    public static string FindQemu()
    {
        MacLog.Write("MacPlatform.FindQemu enter");
        var paths = new[] { "/opt/homebrew/bin/qemu-system-aarch64", "/usr/local/bin/qemu-system-aarch64" }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Path.Combine(p, "qemu-system-aarch64")));
        var result = paths.FirstOrDefault(File.Exists) ?? "/opt/homebrew/bin/qemu-system-aarch64";
        MacLog.Write("MacPlatform.FindQemu exit: " + result);
        return result;
    }

    public GuestProfile ProfileFor(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        return new GuestProfile
        {
            MachineDescription = $"PersonaBot runs your tools in {machine.Name}, a separate ARM64 QEMU VM with an IceWM desktop and Firefox. No host folders or host tools are shared.",
            DesktopUser = machine.DesktopUser,
            DesktopHome = machine.DesktopHome,
            DesktopBrowserProfile = GuestNames.BrowserProfile(machine.DesktopHome),
            AccountStyle = Profile.AccountStyle,
            PackageHint = Profile.PackageHint,
            ReopenNote = Profile.ReopenNote,
            TesterUser = "tester"
        };
    }

    public Task PrepareAsync(Settings settings, Machine machine, Action<string> status, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(status);
        var resources = settings.ForMachine(machine);
        ValidateMachine(resources);
        return MacVmImage.PrepareAsync(machine, resources, status, token);
    }

    public IGuestRuntime CreateRuntime(Settings settings, Machine machine)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(machine);
        MacLog.Write($"MacPlatform.CreateRuntime enter/exit: {machine.Id} at {machine.Resolution}");
        if (CannotRun(machine) is { } reason) throw new InvalidOperationException(reason);
        return new MacQemuRuntime(machine.Folder, machine.Resolution);
    }

    public (string Distribution, string Architecture, string Name) OriginalMachine => ("debian-13", "aarch64", "Debian 13 · ARM64");

    public string? CannotRun(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        return MacVmImage.Supports(machine.Distribution, machine.Architecture) ? null
            : Loc.Format("{0} is not supported on this Mac. Choose an ARM64 Debian or Ubuntu computer.", machine.Name);
    }

    public bool HasHypervisor => true;

    /// <summary>The Mac's machine always runs under HVF; there is nothing to turn off.</summary>
    public bool UsesHypervisor(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return true;
    }

    public string? HypervisorName => null;

    public bool CanChooseVmFolder => true;

    public string? HypervisorAdvice => null;

    public bool CanInstall(CatalogueEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Offered && MacVmImage.Supports(entry.Distribution, entry.Architecture);
    }

    public bool SupportsResolutions => true;

    public bool IsInstalled(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        return File.Exists(Path.Combine(machine.Folder, "desktop.qcow2"));
    }

    public async Task AfterStartAsync(IGuestRuntime runtime, Settings settings, Action<string> status, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(status);
        MacLog.Write("MacPlatform.AfterStartAsync enter");
        status(Loc.Text("Checking the Linux desktop and Firefox…"));
        var result = await runtime.Shell.ExecuteAsync($"test -f {GuestNames.ProvisionedMarker} && DISPLAY=:0 xdotool search --onlyvisible --class firefox", token);
        if (!result.TrimEnd().EndsWith("Exit code: 0", StringComparison.Ordinal))
        {
            throw new IOException(Loc.Text("The Linux desktop is not ready. Check the machine's guest-boot.log and qemu.log."));
        }
        // The session sets 1280 × 800 at boot; any other machine size is applied here.
        var mode = $"{runtime.ScreenBounds.Width}x{runtime.ScreenBounds.Height}";
        if (mode != "1280x800")
        {
            status(Loc.Format("Setting the desktop to {0} × {1}…", runtime.ScreenBounds.Width, runtime.ScreenBounds.Height));
            var resize = await runtime.Shell.ExecuteAsync($"output=$(DISPLAY=:0 xrandr --query | awk '/ connected/{{print $1; exit}}'); test -n \"$output\" && DISPLAY=:0 xrandr --output \"$output\" --mode {mode}", token);
            if (!resize.TrimEnd().EndsWith("Exit code: 0", StringComparison.Ordinal))
            {
                throw new IOException(Loc.Format("The desktop could not be set to {0}: {1}", mode, resize));
            }
        }
        MacLog.Write("MacPlatform.AfterStartAsync exit");
    }

    public Control CreateMachineSettings(Settings settings, Machine? machine = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        MacLog.Write("MacPlatform.CreateMachineSettings enter");
        NormalizeQemu(settings);
        _qemu = new TextBox { Text = settings.QemuPath };
        _cpus = new NumericUpDown { Minimum = 1, Maximum = 64, Value = Math.Min(settings.CpuCount, 4) };
        _ram = new NumericUpDown { Minimum = 2048, Maximum = 131072, Increment = 1024, Value = settings.MemoryMb };
        _disk = new NumericUpDown { Minimum = 10, Maximum = 512, Value = machine == null ? Math.Max(20, settings.DiskGb) : settings.DiskGb };
        var panel = new StackPanel { Spacing = 8 };
        foreach (var (label, control) in new (string, Control)[]
        {
            (Loc.Text("QEMU executable"), _qemu), (Loc.Text("Virtual CPUs"), _cpus), (Loc.Text("RAM · MB"), _ram), (Loc.Text("Persistent disk · GB"), _disk)
        })
        {
            panel.Children.Add(new TextBlock { Text = label });
            panel.Children.Add(control);
        }
        panel.Children.Add(new TextBlock
        {
            Text = Loc.Text("Apple Silicon · Debian 13 · 1280 × 800. Setup downloads Linux and installs Firefox; allow several minutes. No Mac folders are shared. Chat and guest files persist; the desktop restarts on reopening."),
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray
        });
        MacLog.Write("MacPlatform.CreateMachineSettings exit");
        return panel;
    }

    public void ApplyMachineSettings(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        MacLog.Write("MacPlatform.ApplyMachineSettings enter");
        settings.QemuPath = _qemu.Text?.Trim() ?? "";
        settings.CpuCount = (int)(_cpus.Value ?? 4);
        settings.MemoryMb = (int)(_ram.Value ?? 4096);
        settings.DiskGb = (int)(_disk.Value ?? 20);
        ValidateMachine(settings);
        MacLog.Write("MacPlatform.ApplyMachineSettings exit");
    }

    public void ValidateMachine(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        MacLog.Write("MacPlatform.ValidateMachine enter");
        NormalizeQemu(settings);
        if (!File.Exists(settings.QemuPath) || Path.GetFileName(settings.QemuPath) != "qemu-system-aarch64")
        {
            throw new ArgumentException(Loc.Text("Install QEMU with Homebrew and select qemu-system-aarch64."));
        }
        if (settings.CpuCount is < 1 or > 64 || settings.MemoryMb is < 2048 or > 131072 || settings.DiskGb is < 10 or > 512)
        {
            throw new ArgumentException(Loc.Text("Use 1–64 CPUs, 2048–131072 MB RAM and 10–512 GB disk."));
        }
        MacLog.Write("MacPlatform.ValidateMachine exit");
    }

    private static void NormalizeQemu(Settings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.QemuPath) || settings.QemuPath.EndsWith("qemu-system-x86_64.exe", StringComparison.OrdinalIgnoreCase))
        {
            settings.QemuPath = FindQemu();
        }
    }

    public string MachineSummary(IGuestRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return Loc.Format("{0} CPUs · {1} MB · ARM64/HVF · {2} × {3}", runtime.CpuCount, runtime.MemoryMb, runtime.ScreenBounds.Width, runtime.ScreenBounds.Height);
    }
}
