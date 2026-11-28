using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;

namespace PersonaBot.Android;

/// <summary>
/// Keeps PersonaBot's process in the foreground while the Linux desktop runs, so Android does not
/// freeze or kill it when the screen goes off or another app is opened. It holds no state of its
/// own; the desktop and chat live in the app process it protects. Declared in AndroidManifest.xml.
/// </summary>
[Register("com.personabot.app.DesktopService")]
public sealed class DesktopService : Service
{
    private const string ChannelId = "desktop";
    private const int NotificationId = 1;

    public static void Start(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        PersonaBotLog.Info("DesktopService.Start");
        context.StartForegroundService(new Intent(context, typeof(DesktopService)));
    }

    public static void Stop(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        PersonaBotLog.Info("DesktopService.Stop");
        context.StopService(new Intent(context, typeof(DesktopService)));
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        PersonaBotLog.Info($"DesktopService.OnStartCommand: startId={startId}");
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        manager?.CreateNotificationChannel(new NotificationChannel(ChannelId, Loc.Text("Linux desktop"), NotificationImportance.Low));
        var open = PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)), PendingIntentFlags.Immutable);
        var notification = new Notification.Builder(this, ChannelId)
            .SetContentTitle("PersonaBot")
            .SetContentText(Loc.Text("Your Linux testing desktop is running"))
            .SetSmallIcon(global::Android.Resource.Drawable.IcMenuView)
            .SetContentIntent(open)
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
        return StartCommandResult.NotSticky;
    }
}
