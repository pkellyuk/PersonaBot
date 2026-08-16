using System;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Automaton.Core.Services;
using Automaton.Core.Director;

namespace AndroidHelper;

/// <summary>
/// Holds the connection open while the app is not on screen.
///
/// Without this the socket lives only as long as the process, and Android reclaims a
/// backgrounded process at will - which is why the app used to come back dead after the
/// phone had been asleep. A foreground service is the only supported way to keep a
/// long-lived socket, and it is also what keeps the app's network access during Doze.
///
/// The service owns nothing. Everything it touches is the same process-wide connection
/// the activity uses, so the two can never disagree about which socket is current.
/// </summary>
[Service(
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeConnectedDevice)]
public sealed class DirectorConnectionService : Service
{
    private const string ChannelId = "automaton_director_link";
    private const int NotificationId = 7301;

    /// <summary>Sent by the notification's own button when the user wants the link dropped.</summary>
    public const string ActionStop = "com.automaton.androidhelper.STOP_LINK";

    private DirectorSlaveClient? _client;

    /// <summary>Starts the service if the settings can support a connection.</summary>
    public static void Ensure(Context context)
    {
        AutomatonDebug.LogInfo("DirectorConnectionService.Ensure: Entry");

        if (context == null)
        {
            AutomatonDebug.LogError("DirectorConnectionService.Ensure: context is null");
            return;
        }

        if (!DirectorApp.Settings(context).IsComplete)
        {
            AutomatonDebug.LogInfo("DirectorConnectionService.Ensure: Exit - nothing to connect to yet");
            return;
        }

        try
        {
            var intent = new Intent(context, typeof(DirectorConnectionService));

            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                context.StartForegroundService(intent);
            }
            else
            {
                context.StartService(intent);
            }

            AutomatonDebug.LogInfo("DirectorConnectionService.Ensure: Exit - started");
        }
        catch (Exception ex)
        {
            // A start refused in the background is survivable: the activity holds the
            // connection while it is on screen, and will try again on its next resume.
            AutomatonDebug.LogError($"DirectorConnectionService.Ensure: {ex.Message}");
        }
    }

    public override void OnCreate()
    {
        AutomatonDebug.LogInfo("DirectorConnectionService.OnCreate: Entry");
        base.OnCreate();

        CreateChannel();

        AutomatonDebug.LogInfo("DirectorConnectionService.OnCreate: Exit");
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        AutomatonDebug.LogInfo($"DirectorConnectionService.OnStartCommand: Entry - action={intent?.Action ?? "(none)"}");

        if (string.Equals(intent?.Action, ActionStop, StringComparison.Ordinal))
        {
            AutomatonDebug.LogInfo("DirectorConnectionService.OnStartCommand: Exit - stopping on request");
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        StartForeground(NotificationId, BuildNotification());

        _client = DirectorApp.Client(this);
        _client.Start();

        // Sticky: if Android kills the process for memory it is restarted with a null
        // intent, which is exactly the case this service exists for.
        AutomatonDebug.LogInfo("DirectorConnectionService.OnStartCommand: Exit - foreground and connecting");
        return StartCommandResult.Sticky;
    }

    public override IBinder? OnBind(Intent? intent)
    {
        // Nothing binds to this. The connection is reached through DirectorApp.
        return null;
    }

    public override void OnDestroy()
    {
        AutomatonDebug.LogInfo("DirectorConnectionService.OnDestroy: Entry");

        // The client is deliberately left running. The activity may still be on screen,
        // and tearing the socket down here would drop a live conversation just because
        // the service was recycled.
        _client = null;
        base.OnDestroy();

        AutomatonDebug.LogInfo("DirectorConnectionService.OnDestroy: Exit");
    }

    private void CreateChannel()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O)
        {
            return;
        }

        try
        {
            var channel = new NotificationChannel(
                ChannelId,
                "Director link",
                NotificationImportance.Low)
            {
                Description = "Keeps the connection to the Automaton master alive."
            };
            channel.SetShowBadge(false);

            if (GetSystemService(NotificationService) is NotificationManager manager)
            {
                manager.CreateNotificationChannel(channel);
                AutomatonDebug.LogInfo("DirectorConnectionService.CreateChannel: channel created");
                return;
            }

            AutomatonDebug.LogError("DirectorConnectionService.CreateChannel: no notification manager");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorConnectionService.CreateChannel: {ex.Message}");
        }
    }

    private Notification BuildNotification()
    {
        AutomatonDebug.Log("DirectorConnectionService.BuildNotification: Entry");

        var open = PendingIntent.GetActivity(
            this,
            0,
            new Intent(this, typeof(ChatDirectorActivity)).SetFlags(ActivityFlags.SingleTop),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var stop = PendingIntent.GetService(
            this,
            1,
            new Intent(this, typeof(DirectorConnectionService)).SetAction(ActionStop),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        // The channel-aware constructor is API 26+; older phones have no channels at all
        // and take the notification's importance from the deprecated overload.
#pragma warning disable CA1422, CS0618
        var builder = Build.VERSION.SdkInt >= BuildVersionCodes.O
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
#pragma warning restore CA1422, CS0618

        builder = builder
            .SetContentTitle("Automaton Director")!
            .SetContentText("Holding the link to the master.")!
            .SetSmallIcon(Resource.Drawable.appicon_status)!
            .SetOngoing(true)!
            .SetContentIntent(open)!
            .AddAction(new Notification.Action.Builder(
                (Android.Graphics.Drawables.Icon?)null,
                "Disconnect",
                stop)!.Build())!;

        AutomatonDebug.Log("DirectorConnectionService.BuildNotification: Exit");
        return builder.Build()!;
    }
}
