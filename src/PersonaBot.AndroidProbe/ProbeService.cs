using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;

namespace PersonaBot.AndroidProbe;

/// <summary>
/// Runs probe actions in a foreground service, as the product will run its Linux desktop, so
/// the lifetime check measures what Android allows a visible-notification service to keep
/// running with the screen off. "specialUse" is the Android 14+ type that fits a long-lived
/// local sandbox; older releases ignore the type. Declared in AndroidManifest.template.xml, not
/// with [Service], because its specialUse subtype property has no attribute equivalent.
/// </summary>
[Register("com.personabot.probe.ProbeService")]
public sealed class ProbeService : Service
{
    private const string ChannelId = "probe";
    private const int NotificationId = 1;
    private static ProbeCommands? _commands;
    private int _active;

    public static void Enqueue(Context context, Intent? source)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (source?.GetStringExtra("action") is not { Length: > 0 } action)
        {
            ProbeLog.Info("ProbeService.Enqueue: no action extra; nothing queued.");
            return;
        }

        ProbeLog.Info("ProbeService.Enqueue: " + action);
        var intent = new Intent(context, typeof(ProbeService));
        if (source.Extras != null)
        {
            intent.PutExtras(source.Extras);
        }
        context.StartForegroundService(intent);
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        ProbeLog.Info($"ProbeService.OnStartCommand enter: startId={startId} action={intent?.GetStringExtra("action")}");
        StartAsForeground();
        if (intent == null)
        {
            ProbeLog.Info("ProbeService.OnStartCommand exit: restarted without an intent");
            return StartCommandResult.NotSticky;
        }

        _commands ??= new ProbeCommands(ApplicationContext ?? this);
        var commands = _commands;
        Interlocked.Increment(ref _active);
        _ = Task.Run(async () =>
        {
            try
            {
                await commands.RunAsync(intent);
            }
            finally
            {
                if (Interlocked.Decrement(ref _active) == 0)
                {
                    ProbeLog.Info("ProbeService: no runs left; leaving the foreground");
                    StopForeground(StopForegroundFlags.Remove);
                    StopSelf();
                }
            }
        });
        ProbeLog.Info("ProbeService.OnStartCommand exit");
        return StartCommandResult.NotSticky;
    }

    private void StartAsForeground()
    {
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        manager?.CreateNotificationChannel(new NotificationChannel(ChannelId, "Probe runs", NotificationImportance.Low));
        var notification = new Notification.Builder(this, ChannelId)
            .SetContentTitle("PersonaBot probe")
            .SetContentText("Running a Linux probe")
            .SetSmallIcon(Android.Resource.Drawable.IcMenuInfoDetails)
            .SetOngoing(true)
            .Build();
        if (Build.VERSION.SdkInt >= BuildVersionCodes.UpsideDownCake)
        {
            StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
        }
        else
        {
            StartForeground(NotificationId, notification);
        }
    }
}
