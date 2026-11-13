using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace Waiter;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        Settings.KeyStore = new DpapiKeyStore();
        if (args.SequenceEqual(new[] { "--smoke-resume" }))
        {
            SessionSmokeCheck.RunAsync().GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(new[] { "--smoke-vm" }))
        {
            SmokeCheck.RunAsync().GetAwaiter().GetResult();
            return;
        }
        WaiterApp.Preview = args.SequenceEqual(new[] { "--preview-vm" });
        WaiterApp.RestartVm = args.Contains("--restart-vm");
        AppBuilder.Configure<WaiterApp>().UsePlatformDetect().WithInterFont().StartWithClassicDesktopLifetime(args);
    }
}

public sealed class WaiterApp : Application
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
