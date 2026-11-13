using Android.App;
using Android.Content.PM;
using Android.OS;
using Avalonia.Android;

namespace Waiter.Android;

/// <summary>
/// The one activity. Android may stop and later kill the app without a close, so the chat is saved
/// whenever the activity stops; Back closes WAITER properly (saving, then stopping Linux).
/// </summary>
[Activity(Name = "com.waiter.app.MainActivity", Label = "WAITER", MainLauncher = true, Exported = true,
    Theme = "@style/Theme.AppCompat.NoActionBar", LaunchMode = LaunchMode.SingleTask,
    WindowSoftInputMode = global::Android.Views.SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : AvaloniaMainActivity
{
    private bool _closing;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        var smoke = Intent?.GetBooleanExtra("smoke", false) == true;
        WaiterLog.Info($"MainActivity.OnCreate: smoke={smoke}");
        WaiterAndroidApp.ShowMainView(smoke);
        base.OnCreate(savedInstanceState);
        // Android 13+ hides the "desktop is running" notification until the user allows it. The
        // foreground service runs either way; this only makes it visible.
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && !WaiterAndroidApp.SmokeRequested &&
            CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
        {
            RequestPermissions([global::Android.Manifest.Permission.PostNotifications], 1);
        }
    }

    protected override void OnStop()
    {
        WaiterLog.Info("MainActivity.OnStop: saving the chat");
        if (WaiterAndroidApp.View is { } view)
        {
            _ = view.CheckpointChatAsync();
        }
        base.OnStop();
    }

    [Obsolete("Back handling via OnBackPressed is kept for API 26-32 devices.")]
    public override void OnBackPressed()
    {
        if (WaiterAndroidApp.View is not { } view || _closing)
        {
            base.OnBackPressed();
            return;
        }
        _closing = true;
        WaiterLog.Info("MainActivity.OnBackPressed: closing WAITER");
        view.ShutdownCompleted += () =>
        {
            DesktopService.Stop(this);
            FinishAndRemoveTask();
        };
        _ = CloseAsync(view);
    }

    private async Task CloseAsync(WaiterView view)
    {
        if (!await view.ShutdownAsync())
        {
            _closing = false;
        }
    }
}
