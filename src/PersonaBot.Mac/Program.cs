using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace PersonaBot.Mac;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
        {
            Console.Error.WriteLine("PersonaBot Mac requires an Apple Silicon Mac.");
            return 1;
        }
        Settings.DataDirectory = Environment.GetEnvironmentVariable("PERSONABOT_DATA_DIR") is { Length: > 0 } directory
            ? Path.GetFullPath(directory)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "PersonaBot");
        Settings.KeyStore = new KeychainKeyStore();
        var paritySmoke = args.SequenceEqual(new[] { "--smoke-mac-parity" });
        var vmSmoke = args.SequenceEqual(new[] { "--smoke-vm" });
        if (vmSmoke || paritySmoke)
        {
            Settings.DataDirectory = Path.Combine(Settings.Root, "Smoke");
        }
        // Automaton's database and files go in PersonaBot's folder, never ~/.automaton.
        PersonaBotDatabase.ConfigureAutomatonHome();
        MacLog.Write("Program.Main enter");
        try
        {
            if (args.SequenceEqual(new[] { "--diagnose" }))
            {
                Console.WriteLine($"Architecture: {RuntimeInformation.ProcessArchitecture}\n.NET: {Environment.Version}\nLocalApplicationData: {Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)}\nData: {Settings.Root}\nQEMU: {MacPlatform.FindQemu()}");
                return 0;
            }
            if (vmSmoke || paritySmoke)
            {
                return MacSmokeCheck.RunAsync(paritySmoke).GetAwaiter().GetResult() ? 0 : 1;
            }
            if (args.SequenceEqual(new[] { "--smoke-keychain" }))
            {
                return KeychainSmoke();
            }
            if (args.Length != 0 && !args.SequenceEqual(new[] { "--preview-vm" }))
            {
                throw new ArgumentException("Use --diagnose, --smoke-vm, --smoke-mac-parity, --smoke-keychain, --preview-vm, or no arguments.");
            }
            MacApplication.Preview = args.Contains("--preview-vm");
            AppBuilder.Configure<MacApplication>().UsePlatformDetect().WithInterFont()
                .StartWithClassicDesktopLifetime(args);
            return 0;
        }
        catch (Exception ex)
        {
            MacLog.Write("Program.Main failed: " + ex);
            return 1;
        }
        finally
        {
            MacLog.Write("Program.Main exit");
        }
    }

    private static int KeychainSmoke()
    {
        MacLog.Write("Program.KeychainSmoke enter");
        var backend = new NativeKeychain();
        var store = new KeychainKeyStore(backend);
        var value = "Synthetic test value " + Guid.NewGuid().ToString("N") + " ✓";
        var reference = store.Protect(value);
        try
        {
            if (store.Unprotect(reference) != value)
            {
                throw new IOException("Keychain round-trip mismatch.");
            }
            Console.WriteLine("KEYCHAIN_PASS");
            return 0;
        }
        finally
        {
            backend.Delete(reference["keychain:PersonaBot:".Length..]);
            MacLog.Write("Program.KeychainSmoke exit: synthetic item removed");
        }
    }
}

public sealed class MacApplication : Application
{
    public static bool Preview { get; set; }

    public override void Initialize()
    {
        MacLog.Write("MacApplication.Initialize enter");
        Name = Brand.Name;
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
        UiKit.StyleMenus(this);
        MacLog.Write("MacApplication.Initialize exit");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        MacLog.Write("MacApplication.OnFrameworkInitializationCompleted enter");
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MacWindow(Preview);
        }
        base.OnFrameworkInitializationCompleted();
        MacLog.Write("MacApplication.OnFrameworkInitializationCompleted exit");
    }
}
