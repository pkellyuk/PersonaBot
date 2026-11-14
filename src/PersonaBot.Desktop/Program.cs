using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace PersonaBot;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Before anything reads Settings.Root: carry a WAITER install's data over to PersonaBot.
        Settings.MigrateLegacyData(line => System.Diagnostics.Trace.WriteLine(line));
        // Automaton's database and files go in PersonaBot's folder, never %USERPROFILE%\.automaton.
        PersonaBotDatabase.ConfigureAutomatonHome();
        Settings.KeyStore = new DpapiKeyStore();
        if (args.SequenceEqual(new[] { "--smoke-resume" }))
        {
            SessionSmokeCheck.RunAsync().GetAwaiter().GetResult();
            return;
        }
        if (args.Length == 4 && args[0] == "--smoke-cloud")
        {
            Environment.ExitCode = CloudSmokeCheck.RunAsync(args[1], args[2], args[3]).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(new[] { "--smoke-vm" }))
        {
            SmokeCheck.RunAsync().GetAwaiter().GetResult();
            return;
        }
        PersonaBotApp.Preview = args.SequenceEqual(new[] { "--preview-vm" });
        PersonaBotApp.RestartVm = args.Contains("--restart-vm");
        AppBuilder.Configure<PersonaBotApp>().UsePlatformDetect().WithInterFont().StartWithClassicDesktopLifetime(args);
    }
}

public sealed class PersonaBotApp : Application
{
    public static bool Preview { get; set; }
    public static bool RestartVm { get; set; }
    public override void Initialize()
    {
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(Preview, RestartVm);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
