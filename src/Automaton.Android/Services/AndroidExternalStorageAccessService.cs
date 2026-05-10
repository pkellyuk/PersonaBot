using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using global::Android;
using global::Android.App;
using global::Android.Content;
using global::Android.Content.PM;
using global::Android.Net;
using global::Android.OS;
using global::Android.Provider;
using global::AndroidX.Core.App;
using global::AndroidX.Core.Content;
using Automaton.Core.Interfaces;

namespace Automaton.Android.Services;

public sealed class AndroidExternalStorageAccessService : IExternalStorageAccessService
{
    private const int StoragePermissionRequestCode = 44021;

    public async Task EnsureDownloadFolderAccessAsync(CancellationToken cancellationToken = default)
    {
        if ((int)Build.VERSION.SdkInt >= 30)
        {
            await EnsureManageExternalStorageAsync(cancellationToken);
            return;
        }

        await EnsureLegacyStoragePermissionsAsync(cancellationToken);
    }

    private static async Task EnsureManageExternalStorageAsync(CancellationToken cancellationToken)
    {
        if (global::Android.OS.Environment.IsExternalStorageManager)
        {
            return;
        }

        var activity = MainActivity.CurrentActivity
            ?? throw new InvalidOperationException("Android activity is not available to request storage access.");

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnResumed(object? sender, EventArgs args)
        {
            if (global::Android.OS.Environment.IsExternalStorageManager)
            {
                completion.TrySetResult(true);
            }
        }

        MainActivity.ActivityResumed += OnResumed;

        try
        {
            var packageUri = global::Android.Net.Uri.Parse($"package:{activity.PackageName}");
            var intent = new Intent(Settings.ActionManageAppAllFilesAccessPermission, packageUri);
            intent.AddFlags(ActivityFlags.NewTask);

            try
            {
                activity.StartActivity(intent);
            }
            catch (ActivityNotFoundException)
            {
                var fallbackIntent = new Intent(Settings.ActionManageAllFilesAccessPermission);
                fallbackIntent.AddFlags(ActivityFlags.NewTask);
                activity.StartActivity(fallbackIntent);
            }

            using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
            await completion.Task.WaitAsync(TimeSpan.FromMinutes(2), cancellationToken);

            if (!global::Android.OS.Environment.IsExternalStorageManager)
            {
                throw new UnauthorizedAccessException("All files access was not granted.");
            }
        }
        finally
        {
            MainActivity.ActivityResumed -= OnResumed;
        }
    }

    private static async Task EnsureLegacyStoragePermissionsAsync(CancellationToken cancellationToken)
    {
        var activity = MainActivity.CurrentActivity
            ?? throw new InvalidOperationException("Android activity is not available to request storage permissions.");

        var permissions = new[]
        {
            Manifest.Permission.ReadExternalStorage,
            Manifest.Permission.WriteExternalStorage
        };

        var allGranted = permissions.All(permission =>
            ContextCompat.CheckSelfPermission(activity, permission) == Permission.Granted);
        if (allGranted)
        {
            return;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnRequestCompleted(object? sender, PermissionRequestResultEventArgs args)
        {
            if (args.RequestCode != StoragePermissionRequestCode)
            {
                return;
            }

            var granted = args.GrantResults != null &&
                          args.GrantResults.Length == permissions.Length &&
                          args.GrantResults.All(result => result == Permission.Granted);
            if (granted)
            {
                completion.TrySetResult(true);
            }
            else
            {
                completion.TrySetException(new UnauthorizedAccessException("External storage permission was denied."));
            }
        }

        MainActivity.PermissionRequestCompleted += OnRequestCompleted;

        try
        {
            using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
            ActivityCompat.RequestPermissions(activity, permissions, StoragePermissionRequestCode);
            await completion.Task;
        }
        finally
        {
            MainActivity.PermissionRequestCompleted -= OnRequestCompleted;
        }
    }
}
