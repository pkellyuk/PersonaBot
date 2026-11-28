using Android.App;
using Android.Content.PM;
using Android.OS;
using Avalonia.Android;

namespace PersonaBot.Android;

/// <summary>
/// The one activity. Android may stop and later kill the app without a close, so the chat is saved
/// whenever the activity stops; Back closes PersonaBot properly (saving, then stopping Linux).
/// </summary>
[Activity(Name = "com.personabot.app.MainActivity", Label = "PersonaBot", MainLauncher = true, Exported = true,
    Theme = "@style/Theme.AppCompat.NoActionBar", LaunchMode = LaunchMode.SingleTask,
    WindowSoftInputMode = global::Android.Views.SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : AvaloniaMainActivity
{
    private bool _closing;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        var smoke = Intent?.GetBooleanExtra("smoke", false) == true;
        // The device's language, or the one chosen for this app in Android's per-app language settings. .NET does
        // not always report it, so it is read from Android before the interface (and its Loc.Configure) is built.
        var language = Resources?.Configuration?.Locales.Get(0)?.ToLanguageTag();
        PersonaBotLog.Info($"MainActivity.OnCreate: smoke={smoke}, Android language '{language ?? "(unknown)"}'");
        Loc.SetSystemLanguage(language);
        PersonaBotAndroidApp.ShowMainView(smoke);
        base.OnCreate(savedInstanceState);
        // Android 13+ hides the "desktop is running" notification until the user allows it. The
        // foreground service runs either way; this only makes it visible.
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && !PersonaBotAndroidApp.SmokeRequested &&
            CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
        {
            RequestPermissions([global::Android.Manifest.Permission.PostNotifications], 1);
        }
    }

    protected override void OnStop()
    {
        PersonaBotLog.Info("MainActivity.OnStop: saving the chat");
        if (PersonaBotAndroidApp.View is { } view)
        {
            _ = view.CheckpointChatAsync();
        }
        base.OnStop();
    }

    [Obsolete("Back handling via OnBackPressed is kept for API 26-32 devices.")]
    public override void OnBackPressed()
    {
        if (PersonaBotAndroidApp.View is not { } view || _closing)
        {
            base.OnBackPressed();
            return;
        }
        _closing = true;
        PersonaBotLog.Info("MainActivity.OnBackPressed: closing PersonaBot");
        view.ShutdownCompleted += () =>
        {
            DesktopService.Stop(this);
            FinishAndRemoveTask();
        };
        _ = CloseAsync(view);
    }

    private async Task CloseAsync(PersonaBotView view)
    {
        if (!await view.ShutdownAsync())
        {
            _closing = false;
        }
    }
}
