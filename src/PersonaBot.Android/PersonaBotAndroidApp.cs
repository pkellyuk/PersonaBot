using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace PersonaBot.Android;

/// <summary>Android's application object: starts Avalonia with PersonaBot's app.</summary>
[global::Android.App.Application]
public sealed class PersonaBotAndroidApplication : AvaloniaAndroidApplication<PersonaBotAndroidApp>
{
    public PersonaBotAndroidApplication(IntPtr handle, JniHandleOwnership ownership) : base(handle, ownership)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) => base.CustomizeAppBuilder(builder).WithInterFont();
}

/// <summary>
/// The Avalonia application: the shared <see cref="PersonaBotView"/> on an <see cref="AndroidPlatform"/>,
/// or the smoke check when the activity was started with --ez smoke true.
/// </summary>
public sealed class PersonaBotAndroidApp : Avalonia.Application
{
    /// <summary>The single view, so the activity can save the chat when it stops.</summary>
    public static PersonaBotView? View { get; private set; }

    /// <summary>Set by the activity before Avalonia starts.</summary>
    public static bool SmokeRequested { get; set; }

    public override void Initialize()
    {
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        PersonaBotLog.Info("PersonaBotAndroidApp.OnFrameworkInitializationCompleted");
        Settings.KeyStore = new AndroidKeyStore();
        // Automaton's database and files go in PersonaBot's private folder.
        PersonaBotDatabase.ConfigureAutomatonHome();
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Chooses the main view. Called by the activity before Avalonia attaches it: the application
    /// initialises when the process starts, before the activity's intent (smoke or not) is known.
    /// </summary>
    public static void ShowMainView(bool smoke)
    {
        PersonaBotLog.Info($"PersonaBotAndroidApp.ShowMainView enter: smoke={smoke}, existing={View != null}");
        if (Current?.ApplicationLifetime is not ISingleViewApplicationLifetime single)
        {
            PersonaBotLog.Error("PersonaBotAndroidApp.ShowMainView: no single-view lifetime");
            return;
        }
        if (single.MainView != null && !smoke)
        {
            // The activity was recreated in the same process; keep the running desktop and chat.
            return;
        }
        SmokeRequested = smoke;
        var context = global::Android.App.Application.Context;
        var platform = new AndroidPlatform(context);
        if (smoke)
        {
            single.MainView = SmokeView(platform);
        }
        else
        {
            View = new PersonaBotView(platform);
            single.MainView = View;
        }
        DesktopService.Start(context);
        PersonaBotLog.Info("PersonaBotAndroidApp.ShowMainView exit");
    }

    private static Control SmokeView(AndroidPlatform platform)
    {
        var lines = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brushes.White };
        var view = new ScrollViewer { Content = lines, Padding = new Thickness(12), Background = new SolidColorBrush(Color.Parse("#0B1020")) };
        _ = Task.Run(() => AndroidSmokeCheck.RunAsync(platform, text => Dispatcher.UIThread.Post(() =>
        {
            lines.Text += text[..Math.Min(500, text.Length)] + "\n";
            view.ScrollToEnd();
        })));
        return view;
    }
}
