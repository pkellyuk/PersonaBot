using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using System.Runtime.InteropServices;

namespace PersonaBot;

internal static class Program
{
    private const int SmRemoteSession = 0x1000;

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);

    [STAThread]
    public static void Main(string[] args)
    {
        System.Diagnostics.Trace.WriteLine($"Program.Main enter: {args.Length} argument(s)");
        Settings.QemuPathOverride = BundledQemu.ExecutablePath;
        // Leave saved allocations intact when recovering on a host short of committed memory.
        if (int.TryParse(Environment.GetEnvironmentVariable("PERSONABOT_VM_MEMORY_LIMIT_MB"), out var memoryLimit) &&
            memoryLimit is >= 4096 and <= 131072)
            Settings.LaunchVmMemoryLimitMb = memoryLimit;
        // "--data-dir <folder>": a separate PersonaBot with its own settings, chats and machines, e.g. to
        // try the setup wizard without touching the normal install.
        var dataAt = Array.IndexOf(args, "--data-dir");
        if (dataAt >= 0)
        {
            if (dataAt + 1 >= args.Length || string.IsNullOrWhiteSpace(args[dataAt + 1]))
            {
                System.Diagnostics.Trace.TraceWarning("Program.Main: --data-dir without a folder");
                Console.Error.WriteLine("--data-dir needs a folder.");
                Environment.ExitCode = 2;
                return;
            }
            Settings.DataDirectory = Path.GetFullPath(args[dataAt + 1]);
            Directory.CreateDirectory(Settings.DataDirectory);
            System.Diagnostics.Trace.WriteLine($"Program.Main: data directory {Settings.DataDirectory}");
            args = args.Where((_, i) => i != dataAt && i != dataAt + 1).ToArray();
        }
        // "--language <tag>": the language to use where Settings says "Same as this device" (fr, de, zh-Hans… or
        // pseudo), for trying a translation or taking screenshots without changing Windows.
        string? languageOverride = null;
        var languageAt = Array.IndexOf(args, "--language");
        if (languageAt >= 0)
        {
            if (languageAt + 1 >= args.Length || string.IsNullOrWhiteSpace(args[languageAt + 1]))
            {
                System.Diagnostics.Trace.TraceWarning("Program.Main: --language without a language");
                Console.Error.WriteLine("--language needs a language, such as fr or zh-Hans.");
                Environment.ExitCode = 2;
                return;
            }
            languageOverride = args[languageAt + 1];
            System.Diagnostics.Trace.WriteLine($"Program.Main: language override '{languageOverride}'");
            args = args.Where((_, i) => i != languageAt && i != languageAt + 1).ToArray();
        }
        // One PersonaBot per data folder (smoke checks included: they start QEMU in the same machine folder). A second
        // copy brings the running one's window forward and leaves.
        using var instance = SingleInstance.TryAcquire(Settings.Root);
        if (instance == null)
        {
            var asked = SingleInstance.AskRunningToShow(Settings.Root);
            System.Diagnostics.Trace.WriteLine($"Program.Main exit: PersonaBot is already running on {Settings.Root}; {(asked ? "brought it forward" : "it isn't answering yet")}");
            Console.Error.WriteLine($"PersonaBot is already running (data folder {Settings.Root}).");
            Environment.ExitCode = 3;
            return;
        }
        PersonaBotApp.Instance = instance;
        // Automaton's database and files go in PersonaBot's folder, never %USERPROFILE%\.automaton.
        PersonaBotDatabase.ConfigureAutomatonHome();
        System.Diagnostics.Trace.WriteLine($"Program.Main: Automaton home configured; QEMU {BundledQemu.ExecutablePath}");
        Settings.KeyStore = new DpapiKeyStore();
        // Syslog, before anything else logs: everything PersonaBot and Automaton write, and the machines' logs if chosen.
        // The language too, before any window, message or start-up error is worded.
        WindowsLanguages.Apply();
        if (languageOverride != null) Loc.SetSystemLanguage(languageOverride);
        try
        {
            var saved = Settings.Load();
            PersonaBotLogging.Apply(saved.Logging ?? new LogSettings());
            Loc.Configure(saved.Language);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Trace.WriteLine("Program.Main: settings unreadable, syslog stays off and the language follows Windows: " + ex.Message);
            Loc.Configure(null);
        }
        if (args.Length == 2 && args[0] == "--smoke-rescue")
        {
            Environment.ExitCode = RescueSmokeCheck.RunAsync(args[1]).GetAwaiter().GetResult();
            return;
        }
        if (args.Length is 2 or 3 && args[0] == "--smoke-android")
        {
            System.Diagnostics.Trace.WriteLine("Program.Main: running the Android smoke check");
            Environment.ExitCode = AndroidGuestSmokeCheck.RunAsync(args[1], args.Length == 3 ? args[2] : "aarch64").GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(new[] { "--smoke-resume" }))
        {
            System.Diagnostics.Trace.WriteLine("Program.Main: running the session resume smoke check");
            SessionSmokeCheck.RunAsync().GetAwaiter().GetResult();
            return;
        }
        if (args.Length == 4 && args[0] == "--smoke-cloud")
        {
            System.Diagnostics.Trace.WriteLine($"Program.Main: running the cloud smoke check for {args[1]} {args[2]}");
            Environment.ExitCode = CloudSmokeCheck.RunAsync(args[1], args[2], args[3]).GetAwaiter().GetResult();
            return;
        }
        if (args.Length == 4 && args[0] == "--smoke-gpu")
        {
            System.Diagnostics.Trace.WriteLine($"Program.Main: running the shared GPU smoke check for {args[1]} {args[2]}");
            Environment.ExitCode = CloudSmokeCheck.RunAsync(args[1], args[2], args[3], requireSharedGpu: true).GetAwaiter().GetResult();
            return;
        }
        if (args.Length == 4 && args[0] == "--smoke-mini-browser")
        {
            Environment.ExitCode = CloudSmokeCheck.RunAsync(args[1], args[2], args[3], requireSharedGpu: true,
                verifyMiniBrowser: true).GetAwaiter().GetResult();
            return;
        }
        if (args.Length == 4 && args[0] == "--smoke-chat-vnc")
        {
            Environment.ExitCode = BotDisplaySmokeCheck.RunAsync(args[1], args[2], args[3], parallelChatsOnly: true).GetAwaiter().GetResult();
            return;
        }
        if (args.Length is 4 or 5 && args[0] == "--smoke-vps")
        {
            System.Diagnostics.Trace.WriteLine($"Program.Main: running the bot display smoke check for {args[1]} {args[2]}");
            Environment.ExitCode = BotDisplaySmokeCheck.RunAsync(args[1], args[2], args[3], args.Length == 5 ? args[4] : "gnome").GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(new[] { "--smoke-vm" }))
        {
            System.Diagnostics.Trace.WriteLine("Program.Main: running the Tiny Core smoke check");
            SmokeCheck.RunAsync().GetAwaiter().GetResult();
            return;
        }
        if (args.Length > 0 && args[0].StartsWith("--smoke", StringComparison.Ordinal)) System.Diagnostics.Trace.TraceWarning($"Program.Main: unrecognised smoke check '{args[0]}' with {args.Length - 1} argument(s); starting the app");
        PersonaBotApp.Preview = args.SequenceEqual(new[] { "--preview-vm" });
        PersonaBotApp.RestartVm = args.Contains("--restart-vm");
        var previewAt = Array.IndexOf(args, "--android-screen-preview");
        if (previewAt >= 0)
        {
            if (previewAt + 1 >= args.Length || !System.Net.IPAddress.TryParse(args[previewAt + 1], out var address) ||
                !ScreenPreviewProtocol.IsLocalAddress(address))
            {
                Console.Error.WriteLine("--android-screen-preview needs the PC's private IPv4 address.");
                Environment.ExitCode = 2;
                return;
            }
            PersonaBotApp.AndroidPreviewAddress = address;
        }
        System.Diagnostics.Trace.WriteLine($"Program.Main: starting the desktop app, preview={PersonaBotApp.Preview}, restartVm={PersonaBotApp.RestartVm}");
        var builder = AppBuilder.Configure<PersonaBotApp>().UsePlatformDetect().WithInterFont();
        if (GetSystemMetrics(SmRemoteSession) != 0)
        {
            // Remote Desktop can stall the accelerated compositor during moves and resizes.
            // This controls the Windows UI only. QEMU still initializes its own graphics backend.
            builder.With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.Software],
                CompositionMode = [Win32CompositionMode.RedirectionSurface]
            });
            System.Diagnostics.Trace.WriteLine("Program.Main: using software UI composition for Remote Desktop");
        }
        builder.StartWithClassicDesktopLifetime(args);
    }
}

public sealed class PersonaBotApp : Application
{
    public static bool Preview { get; set; }
    public static bool RestartVm { get; set; }
    internal static System.Net.IPAddress? AndroidPreviewAddress { get; set; }
    /// <summary>The data folder's lock this copy holds (see <see cref="SingleInstance"/>).</summary>
    internal static SingleInstance? Instance { get; set; }
    public override void Initialize()
    {
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
        UiKit.StyleMenus(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        System.Diagnostics.Trace.WriteLine($"PersonaBotApp.OnFrameworkInitializationCompleted: lifetime {ApplicationLifetime?.GetType().Name ?? "none"}");
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(Preview, RestartVm);
            desktop.MainWindow = window;
            // Started again on the same data folder: come to the front (restored if minimised) instead.
            Instance?.OnShowRequested(() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                System.Diagnostics.Trace.WriteLine($"PersonaBotApp: showing the window for a second copy (state {window.WindowState})");
                window.ShowFromTray();
            }));
        }
        base.OnFrameworkInitializationCompleted();
    }
}
