using System;
using System.Threading;
using System.Threading.Tasks;
using global::Android;
using global::Android.App;
using global::Android.Content;
using global::Android.Content.PM;
using global::Android.OS;
using global::AndroidX.Core.App;
using global::AndroidX.Core.Content;
using Automaton.Core.Services;

namespace Automaton.Android.Services;

/// <summary>
/// Holds the slave link to the master open while the app is not on screen.
///
/// Without this the socket lives only as long as the process, and Android reclaims a
/// backgrounded process at will - so the phone comes back off a sleep with no link, and a
/// master that still lists the device. A foreground service is the only supported way to
/// keep a long-lived socket, and it is also what keeps network access during Doze.
///
/// The service owns nothing. Everything it touches is the same process-wide link the app
/// uses, reached through <see cref="SlaveLinkHolder"/>, so the two can never disagree
/// about which socket is current. This is the same arrangement the Android Director uses
/// for its own link.
/// </summary>
[Service(
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeConnectedDevice)]
public sealed class SlaveLinkService : Service
{
    private const string ChannelId = "automaton_master_link";
    private const int NotificationId = 7302;
    private const int NotificationPermissionRequestCode = 44022;

    /// <summary>
    /// How long a service that started before the app waits for something to hold.
    ///
    /// Android restarts a sticky service with a null intent, which can happen before -
    /// or without - the Avalonia app being built. Waiting lets the normal restart heal
    /// itself; giving up stops a notification hanging around with no link behind it.
    /// </summary>
    private static readonly TimeSpan AttachWait = TimeSpan.FromSeconds(60);

    /// <summary>Sent by the notification's own button when the user wants the hold dropped.</summary>
    public const string ActionStop = "com.automaton.android.STOP_MASTER_LINK";

    private CancellationTokenSource? _attachWaitCts;
    private bool _isWaitingForAttach;

    /// <summary>
    /// Starts the service, and asks for the notification permission if an activity is
    /// available to ask through. Called when the connection config says slave mode.
    /// </summary>
    public static void Ensure()
    {
        AutomatonDebug.LogInfo("SlaveLinkService.Ensure: Entry");

        var context = global::Android.App.Application.Context;
        if (context == null)
        {
            AutomatonDebug.LogError("SlaveLinkService.Ensure: no application context");
            return;
        }

        RequestNotificationPermission(context);

        try
        {
            var intent = new Intent(context, typeof(SlaveLinkService));

            if (OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                context.StartForegroundService(intent);
            }
            else
            {
                context.StartService(intent);
            }

            AutomatonDebug.LogInfo("SlaveLinkService.Ensure: Exit - started");
        }
        catch (Exception ex)
        {
            // A start refused in the background is survivable: the app holds the link
            // while it is on screen, and will try again the next time config is applied.
            AutomatonDebug.LogError($"SlaveLinkService.Ensure: {ex.Message}");
        }
    }

    /// <summary>Stops holding the link. Called when the connection config leaves slave mode.</summary>
    public static void Stop()
    {
        AutomatonDebug.LogInfo("SlaveLinkService.Stop: Entry");

        var context = global::Android.App.Application.Context;
        if (context == null)
        {
            AutomatonDebug.LogError("SlaveLinkService.Stop: no application context");
            return;
        }

        try
        {
            context.StopService(new Intent(context, typeof(SlaveLinkService)));
            AutomatonDebug.LogInfo("SlaveLinkService.Stop: Exit - stopped");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"SlaveLinkService.Stop: {ex.Message}");
        }
    }

    public override void OnCreate()
    {
        AutomatonDebug.LogInfo("SlaveLinkService.OnCreate: Entry");
        base.OnCreate();

        CreateChannel();

        AutomatonDebug.LogInfo("SlaveLinkService.OnCreate: Exit");
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        AutomatonDebug.LogInfo($"SlaveLinkService.OnStartCommand: Entry - action={intent?.Action ?? "(none)"}");

        if (string.Equals(intent?.Action, ActionStop, StringComparison.Ordinal))
        {
            AutomatonDebug.LogInfo("SlaveLinkService.OnStartCommand: Exit - stopping on request");
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        // Must happen within a few seconds of the start, whether or not there is anything
        // to hold yet, or Android kills the service for never showing itself.
        StartForeground(NotificationId, BuildNotification());

        if (SlaveLinkHolder.StartLink())
        {
            // Sticky: if Android kills the process for memory it is restarted with a null
            // intent, which is exactly the case this service exists for.
            AutomatonDebug.LogInfo("SlaveLinkService.OnStartCommand: Exit - foreground and holding");
            return StartCommandResult.Sticky;
        }

        BeginWaitingForAttach();

        AutomatonDebug.LogInfo("SlaveLinkService.OnStartCommand: Exit - foreground, waiting for the app");
        return StartCommandResult.Sticky;
    }

    public override IBinder? OnBind(Intent? intent)
    {
        // Nothing binds to this. The link is reached through SlaveLinkHolder.
        return null;
    }

    public override void OnDestroy()
    {
        AutomatonDebug.LogInfo("SlaveLinkService.OnDestroy: Entry");

        EndWaitingForAttach();

        // The link is deliberately left running. The app may still be on screen, and
        // tearing the socket down here would drop live remote sessions just because the
        // service was recycled.
        base.OnDestroy();

        AutomatonDebug.LogInfo("SlaveLinkService.OnDestroy: Exit");
    }

    /// <summary>
    /// Waits for the app to hand over its link, and gives up if it never does.
    /// </summary>
    private void BeginWaitingForAttach()
    {
        AutomatonDebug.LogInfo("SlaveLinkService.BeginWaitingForAttach: Entry");

        if (_isWaitingForAttach)
        {
            AutomatonDebug.LogInfo("SlaveLinkService.BeginWaitingForAttach: Exit - already waiting");
            return;
        }

        _isWaitingForAttach = true;
        _attachWaitCts = new CancellationTokenSource();
        SlaveLinkHolder.Attached += OnLinkAttached;

        var token = _attachWaitCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(AttachWait, token).ConfigureAwait(false);
            }
            catch (System.OperationCanceledException)
            {
                AutomatonDebug.LogInfo("SlaveLinkService.BeginWaitingForAttach: wait cancelled");
                return;
            }

            if (SlaveLinkHolder.IsAttached)
            {
                AutomatonDebug.LogInfo("SlaveLinkService.BeginWaitingForAttach: attached during the wait");
                return;
            }

            // Nothing to hold. A service that stops itself is not restarted by Android,
            // so this does not loop.
            AutomatonDebug.LogInfo("SlaveLinkService.BeginWaitingForAttach: no link appeared, stopping");
            StopSelf();
        });

        AutomatonDebug.LogInfo("SlaveLinkService.BeginWaitingForAttach: Exit");
    }

    private void EndWaitingForAttach()
    {
        AutomatonDebug.Log("SlaveLinkService.EndWaitingForAttach: Entry");

        if (!_isWaitingForAttach)
        {
            AutomatonDebug.Log("SlaveLinkService.EndWaitingForAttach: Exit - not waiting");
            return;
        }

        _isWaitingForAttach = false;
        SlaveLinkHolder.Attached -= OnLinkAttached;

        try
        {
            _attachWaitCts?.Cancel();
            _attachWaitCts?.Dispose();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"SlaveLinkService.EndWaitingForAttach: {ex.Message}");
        }

        _attachWaitCts = null;

        AutomatonDebug.Log("SlaveLinkService.EndWaitingForAttach: Exit");
    }

    private void OnLinkAttached(object? sender, EventArgs e)
    {
        AutomatonDebug.LogInfo("SlaveLinkService.OnLinkAttached: Entry");

        EndWaitingForAttach();
        SlaveLinkHolder.StartLink();

        AutomatonDebug.LogInfo("SlaveLinkService.OnLinkAttached: Exit");
    }

    /// <summary>
    /// Asks for POST_NOTIFICATIONS on the versions that gate it. The service runs either
    /// way; without the permission its notification is simply not shown.
    /// </summary>
    private static void RequestNotificationPermission(Context context)
    {
        AutomatonDebug.Log("SlaveLinkService.RequestNotificationPermission: Entry");

        if (context == null)
        {
            AutomatonDebug.LogError("SlaveLinkService.RequestNotificationPermission: context is null");
            return;
        }

        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            AutomatonDebug.Log("SlaveLinkService.RequestNotificationPermission: Exit - not gated below API 33");
            return;
        }

        if (ContextCompat.CheckSelfPermission(context, Manifest.Permission.PostNotifications) == Permission.Granted)
        {
            AutomatonDebug.Log("SlaveLinkService.RequestNotificationPermission: Exit - already granted");
            return;
        }

        var activity = MainActivity.CurrentActivity;
        if (activity == null)
        {
            AutomatonDebug.LogInfo("SlaveLinkService.RequestNotificationPermission: Exit - no activity to ask through");
            return;
        }

        try
        {
            ActivityCompat.RequestPermissions(
                activity,
                new[] { Manifest.Permission.PostNotifications },
                NotificationPermissionRequestCode);

            AutomatonDebug.LogInfo("SlaveLinkService.RequestNotificationPermission: Exit - requested");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"SlaveLinkService.RequestNotificationPermission: {ex.Message}");
        }
    }

    private void CreateChannel()
    {
        AutomatonDebug.Log("SlaveLinkService.CreateChannel: Entry");

        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            AutomatonDebug.Log("SlaveLinkService.CreateChannel: Exit - no channels below API 26");
            return;
        }

        try
        {
            var channel = new NotificationChannel(
                ChannelId,
                GetString(Resource.String.master_link_channel_name),
                NotificationImportance.Low)
            {
                Description = GetString(Resource.String.master_link_channel_description)
            };
            channel.SetShowBadge(false);

            if (GetSystemService(NotificationService) is NotificationManager manager)
            {
                manager.CreateNotificationChannel(channel);
                AutomatonDebug.Log("SlaveLinkService.CreateChannel: Exit - channel created");
                return;
            }

            AutomatonDebug.LogError("SlaveLinkService.CreateChannel: no notification manager");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"SlaveLinkService.CreateChannel: {ex.Message}");
        }
    }

    private Notification BuildNotification()
    {
        AutomatonDebug.Log("SlaveLinkService.BuildNotification: Entry");

        var open = PendingIntent.GetActivity(
            this,
            0,
            new Intent(this, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var stop = PendingIntent.GetService(
            this,
            1,
            new Intent(this, typeof(SlaveLinkService)).SetAction(ActionStop),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        // The channel-aware constructor is API 26+; older phones have no channels at all
        // and take the notification's importance from the deprecated overload.
#pragma warning disable CA1416, CA1422, CS0618
        var builder = Build.VERSION.SdkInt >= BuildVersionCodes.O
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
#pragma warning restore CA1416, CA1422, CS0618

        builder = builder
            .SetContentTitle(GetString(Resource.String.master_link_title))!
            .SetContentText(GetString(Resource.String.master_link_text))!
            .SetSmallIcon(Resource.Drawable.link_status)!
            .SetOngoing(true)!
            .SetContentIntent(open)!
            .AddAction(new Notification.Action.Builder(
                (global::Android.Graphics.Drawables.Icon?)null,
                GetString(Resource.String.master_link_stop),
                stop)!.Build())!;

        AutomatonDebug.Log("SlaveLinkService.BuildNotification: Exit");
        return builder.Build()!;
    }
}
