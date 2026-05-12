using System;
using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia;
using Avalonia.Android;
using Automaton.Core.Services;

namespace Automaton.Android;

[Activity(
    Label = "Automaton",
    Theme = "@style/MyTheme.NoActionBar",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    WindowSoftInputMode = SoftInput.AdjustResize | SoftInput.StateHidden,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode | ConfigChanges.SmallestScreenSize)]
public class MainActivity : AvaloniaMainActivity
{
    public static MainActivity? CurrentActivity { get; private set; }

    public static event EventHandler? ActivityResumed;
    public static event EventHandler<PermissionRequestResultEventArgs>? PermissionRequestCompleted;

    protected override void OnCreate(Bundle savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        CurrentActivity = this;
        Window?.SetSoftInputMode(SoftInput.AdjustResize | SoftInput.StateHidden);
    }

    protected override void OnResume()
    {
        base.OnResume();
        CurrentActivity = this;
        SystemEvents.RaiseApplicationResumed();
        ActivityResumed?.Invoke(this, EventArgs.Empty);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        PermissionRequestCompleted?.Invoke(this, new PermissionRequestResultEventArgs(requestCode, permissions, grantResults));
    }
}

public sealed class PermissionRequestResultEventArgs : EventArgs
{
    public PermissionRequestResultEventArgs(int requestCode, string[] permissions, Permission[] grantResults)
    {
        RequestCode = requestCode;
        Permissions = permissions;
        GrantResults = grantResults;
    }

    public int RequestCode { get; }

    public string[] Permissions { get; }

    public Permission[] GrantResults { get; }
}
