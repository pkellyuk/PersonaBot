using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Android;
using Android.App;
using Android.App.Job;
using Android.Content;
using Android.Content.PM;

namespace PersonaBot;

[Service(Exported = true, Permission = "android.permission.BIND_JOB_SERVICE")]
public sealed class ReplyNotificationJob : JobService
{
    internal const string OpenReplyAction = "com.personabot.companion.OPEN_REPLY";
    private const int JobId = 38415;
    private const int NotificationId = 1;
    private const string ChannelId = "bot-replies";
    private const string EnabledSince = "reply-notifications-since";
    private const string CheckedChats = "reply-notifications-chats";
    private CancellationTokenSource? _job;

    private sealed record ChatCheck(DateTimeOffset Updated, DateTimeOffset LatestReply);

    internal static bool IsEnabled(ISharedPreferences preferences) => preferences.GetLong(EnabledSince, 0) != 0;

    internal static bool CanNotify(Context context)
    {
        return context.GetSystemService(NotificationService) is NotificationManager manager &&
            manager.AreNotificationsEnabled() &&
            (!OperatingSystem.IsAndroidVersionAtLeast(33) ||
                context.CheckSelfPermission(Manifest.Permission.PostNotifications) == Permission.Granted) &&
            manager.GetNotificationChannel(ChannelId)?.Importance != NotificationImportance.None;
    }

    internal static bool Enable(Context context, ISharedPreferences preferences)
    {
        if (!CanNotify(context) || context.GetSystemService(JobSchedulerService) is not JobScheduler scheduler)
            return false;
        if (!preferences.Edit()!.PutLong(EnabledSince, DateTimeOffset.UtcNow.UtcTicks)!.Remove(CheckedChats)!.Commit())
            return false;
        using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(ReplyNotificationJob)));
        using var builder = new JobInfo.Builder(JobId, component);
        using var info = builder.SetRequiredNetworkType(NetworkType.Any)!
            .SetPeriodic((long)TimeSpan.FromMinutes(15).TotalMilliseconds)!
            .SetPersisted(true)!.Build()!;
        try
        {
            if (scheduler.Schedule(info) == JobScheduler.ResultSuccess) return true;
        }
        catch (Java.Lang.SecurityException ex)
        {
            global::Android.Util.Log.Warn("PersonaBot", $"Could not schedule reply notifications: {ex.Message}");
        }
        Disable(context, preferences);
        return false;
    }

    internal static void Disable(Context context, ISharedPreferences preferences)
    {
        preferences.Edit()!.Remove(EnabledSince)!.Remove(CheckedChats)!.Apply();
        (context.GetSystemService(JobSchedulerService) as JobScheduler)?.Cancel(JobId);
        (context.GetSystemService(NotificationService) as NotificationManager)?.CancelAll();
    }

    public override bool OnStartJob(JobParameters? parameters)
    {
        if (parameters == null) return false;
        var preferences = GetSharedPreferences("companion", FileCreationMode.Private)!;
        if (!IsEnabled(preferences) || !CanNotify(this)) return false;
        var run = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        _job = run;
        _ = CheckAsync(parameters, preferences, run);
        return true;
    }

    public override bool OnStopJob(JobParameters? parameters)
    {
        var job = _job;
        _job = null;
        job?.Cancel();
        return false;
    }

    private async Task CheckAsync(JobParameters parameters, ISharedPreferences preferences, CancellationTokenSource run)
    {
        try
        {
            var enabledAt = preferences.GetLong(EnabledSince, 0);
            if (enabledAt == 0 || preferences.GetString("device", null) is not { } pairing)
                return;

            var vault = new Android.AndroidKeyStore();
            CompanionDirectoryAccess? directory = null;
            if (preferences.GetString("directory", null) is { } saved)
            {
                try { directory = JsonSerializer.Deserialize<CompanionDirectoryAccess>(vault.Unprotect(saved)); }
                catch (Exception ex) when (ex is JsonException or FormatException or Java.Lang.Exception or InvalidOperationException) { }
            }
            var client = new CompanionClient(vault.Unprotect(pairing), directory);
            var overview = await client.RequestAsync(new("overview"), run.Token);
            if (overview.Error != null || overview.Chats is not { } chats) return;

            var since = new DateTimeOffset(enabledAt, TimeSpan.Zero);
            var checkedChats = ReadCheckedChats(preferences);
            foreach (var chat in chats.Where(chat => chat.Updated >= since).OrderBy(chat => chat.Updated))
            {
                run.Token.ThrowIfCancellationRequested();
                var tag = JsonSerializer.Serialize(chat.Key);
                checkedChats.TryGetValue(tag, out var previous);
                if (previous != null && chat.Updated <= previous.Updated) continue;
                var history = await client.RequestAsync(new("history", chat.Key), run.Token);
                if (history.Error != null || history.Messages is not { } messages) continue;
                run.Token.ThrowIfCancellationRequested();
                if (preferences.GetLong(EnabledSince, 0) != enabledAt || !CanNotify(this)) return;

                var lastReply = previous?.LatestReply ?? since;
                var reply = messages.Where(message => message.Role == "PersonaBot" &&
                    message.Time > lastReply && !string.IsNullOrWhiteSpace(message.Text))
                    .MaxBy(message => message.Time);
                if (reply != null) PostReply(chat, tag);

                checkedChats[tag] = new ChatCheck(chat.Updated, reply?.Time ?? lastReply);
                var retained = checkedChats.OrderByDescending(item => item.Value.Updated).Take(500)
                    .ToDictionary(item => item.Key, item => item.Value);
                preferences.Edit()!.PutString(CheckedChats, JsonSerializer.Serialize(retained))!.Apply();
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or HttpRequestException or OperationCanceledException or
            AuthenticationException or JsonException or FormatException or InvalidOperationException or Java.Lang.Exception)
        {
            global::Android.Util.Log.Debug("PersonaBot", $"Reply notification check ended: {ex.GetType().Name}");
        }
        finally
        {
            if (_job == run)
            {
                _job = null;
                JobFinished(parameters, false);
            }
            run.Dispose();
        }
    }

    private static Dictionary<string, ChatCheck> ReadCheckedChats(ISharedPreferences preferences)
    {
        try
        {
            return preferences.GetString(CheckedChats, null) is { } value
                ? JsonSerializer.Deserialize<Dictionary<string, ChatCheck>>(value) ?? []
                : [];
        }
        catch (JsonException) { return []; }
    }

    private void PostReply(CompanionChat chat, string tag)
    {
        if (GetSystemService(NotificationService) is not NotificationManager manager) return;
        Loc.SetSystemLanguage(Resources?.Configuration?.Locales.Get(0)?.ToLanguageTag());
        Loc.Configure(null);
        using var channel = new NotificationChannel(ChannelId, Loc.Text("Reply notifications"), NotificationImportance.Default);
        manager.CreateNotificationChannel(channel);
        using var intent = new Intent(this, typeof(MainActivity));
        intent.SetAction(OpenReplyAction);
        intent.SetData(global::Android.Net.Uri.FromParts("personabot", tag, null));
        intent.SetFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        intent.PutExtra("machine", chat.Key.MachineId);
        intent.PutExtra("persona", chat.Key.PersonaId);
        intent.PutExtra("chat", chat.Key.ChatId);
        using var pending = PendingIntent.GetActivity(this, 0, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var notification = new Notification.Builder(this, ChannelId)
            .SetSmallIcon(AndroidCompanion.Resource.Drawable.reply_notification)!
            .SetContentTitle(Loc.Format("New reply from {0}", chat.Persona))!
            .SetContentText(chat.Title)!
            .SetContentIntent(pending)!
            .SetAutoCancel(true)!
            .SetVisibility(NotificationVisibility.Private)!
            .SetCategory(Notification.CategoryMessage)!
            .Build();
        manager.Notify(tag, NotificationId, notification);
    }
}
