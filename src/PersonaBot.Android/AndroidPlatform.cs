using Android.Content;
using Android.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PersonaBot.Android.Proot;

namespace PersonaBot.Android;

/// <summary>PersonaBot on Android: Debian under proot, installed on first run, with no machine sizing to ask for.</summary>
public sealed class AndroidPlatform : IPersonaBotPlatform
{
    private readonly Context _context;

    public AndroidPlatform(Context context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        var native = context.ApplicationInfo?.NativeLibraryDir ?? throw new InvalidOperationException("No native library directory.");
        var files = context.FilesDir?.AbsolutePath ?? throw new InvalidOperationException("No files directory.");
        var cache = context.CacheDir?.AbsolutePath ?? throw new InvalidOperationException("No cache directory.");
        Host = new ProotHost(native, files, cache);
        Installer = new RootfsInstaller(Host, name => context.Assets?.Open("guest/" + name) ?? throw new FileNotFoundException(name));
    }

    public ProotHost Host { get; }

    public RootfsInstaller Installer { get; }

    public string HostName => "Android";

    public GuestProfile Profile => GuestProfile.AndroidProot;

    public string ApiKeyHint => Loc.Text("API key (encrypted with Android Keystore)");

    /// <summary>Phones get tabs; tablets (600dp and wider on the short side) get the side-by-side workspace.</summary>
    public bool PreferCompactLayout => (_context.Resources?.Configuration?.SmallestScreenWidthDp ?? 0) < 600;

    public Task PrepareAsync(Settings settings, Machine machine, Action<string> status, CancellationToken token) => Installer.EnsureAsync(status, token);

    public GuestProfile ProfileFor(Machine machine) => Profile;

    public IGuestRuntime CreateRuntime(Settings settings, Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (CannotRun(machine) is { } reason) throw new InvalidOperationException(reason);
        return new ProotRuntime(Host, Installer, DnsServers, MemoryMb());
    }

    /// <summary>Android has one built-in Debian under proot, on the phone's own CPU; there is nothing to switch to.</summary>
    public (string Distribution, string Architecture, string Name) OriginalMachine => ("debian-13-proot", MachineCatalog.HostArchitecture, "Debian 13 (built in)");

    public string? CannotRun(Machine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        return machine.IsOriginal ? null : Loc.Text("Android runs only its built-in Debian.");
    }

    public bool HasHypervisor => true;

    /// <summary>proot runs on the phone's own CPU: nothing is emulated.</summary>
    public bool UsesHypervisor(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return true;
    }

    public string? HypervisorName => null;

    public string? HypervisorAdvice => null;

    /// <summary>The built-in Debian lives in the app's private storage.</summary>
    public bool CanChooseVmFolder => false;

    /// <summary>Android has one built-in Debian (DISTROS.md §5): the choice is fixed.</summary>
    public bool CanInstall(CatalogueEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return false;
    }

    /// <summary>The proot desktop is a fixed 1280 × 800 Xvfb screen.</summary>
    public bool SupportsResolutions => false;

    public bool IsInstalled(Machine machine) => true;

    public Task AfterStartAsync(IGuestRuntime runtime, Settings settings, Action<string> status, CancellationToken token) => Task.CompletedTask;

    public Control CreateMachineSettings(Settings settings, Machine? machine = null)
    {
        var free = new global::Android.OS.StatFs(_context.FilesDir!.AbsolutePath).AvailableBytes / (1024 * 1024 * 1024.0);
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = Loc.Format("PersonaBot installs Debian Linux with IceWM, Firefox ESR and Tesseract inside this app on first run: a download of about 100 MB that grows to about " +
                "1.5 GB. This device has {0:0.#} GB free. The desktop is 1280 × 800 and uses this device's own CPU. It cannot see your files, apps or accounts; it " +
                "uses this device's network for public and local development sites.", free),
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.LightGray
        });
        return panel;
    }

    public void ApplyMachineSettings(Settings settings) => ValidateMachine(settings);

    public void ValidateMachine(Settings settings) => ArgumentNullException.ThrowIfNull(settings);

    public string MachineSummary(IGuestRuntime runtime) => Loc.Format("{0} · {1} cores · 1280 × 800", runtime.Description, runtime.CpuCount);

    /// <summary>The active network's DNS servers, for the guest's resolv.conf.</summary>
    private IReadOnlyList<string> DnsServers()
    {
        try
        {
            var connectivity = (ConnectivityManager?)_context.GetSystemService(Context.ConnectivityService);
            var properties = connectivity?.GetLinkProperties(connectivity.ActiveNetwork);
            var servers = properties?.DnsServers?.Select(a => a.HostAddress).Where(a => !string.IsNullOrEmpty(a)).Cast<string>().ToList() ?? [];
            PersonaBotLog.Info("AndroidPlatform.DnsServers: " + string.Join(", ", servers));
            return servers.Count > 0 ? servers : ["8.8.8.8", "1.1.1.1"];
        }
        catch (Exception ex)
        {
            PersonaBotLog.Warn("AndroidPlatform.DnsServers: " + ex.Message);
            return ["8.8.8.8", "1.1.1.1"];
        }
    }

    private int MemoryMb()
    {
        var activity = (global::Android.App.ActivityManager?)_context.GetSystemService(Context.ActivityService);
        var info = new global::Android.App.ActivityManager.MemoryInfo();
        activity?.GetMemoryInfo(info);
        return (int)(info.TotalMem / (1024 * 1024));
    }
}
