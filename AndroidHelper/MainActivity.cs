using Android.App;
using Android.Content.PM;
using Android.OS;
using Avalonia.Android;

namespace AndroidHelper;

[Activity(
    Label = "Android Helper",
    Theme = "@style/Theme.AppCompat.Light.NoActionBar",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
    }
}
