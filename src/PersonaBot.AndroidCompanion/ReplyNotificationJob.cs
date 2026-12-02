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
    internal const string CheckedChats = "reply-notifications-chats";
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
        if (!preferences.Edit()!.PutLong(EnabledSince, DateTimeOffset.UtcNow.UtcTicks)!.Commit())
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
        var edit = preferences.Edit()!.Remove(EnabledSince)!.Remove(CheckedChats)!;
        foreach (var pc in PcPairingPreferences.Read(preferences).Pcs)
            edit.Remove(SavedPcPairings.ChatPreference(pc.Id, CheckedChats));
        edit.Apply();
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
            if (enabledAt == 0 || PcPairingPreferences.Read(preferences).Active is not { } pc)
                return;

            var vault = new Android.AndroidKeyStore();
            var client = new CompanionClient(vault.Unprotect(pc.Device), pc.ReadDirectory(vault));
            var overview = await client.RequestAsync(new("overview"), run.Token);
            if (overview.Error != null || overview.Chats is not { } chats) return;

            var since = new DateTimeOffset(enabledAt, TimeSpan.Zero);
            var preference = SavedPcPairings.ChatPreference(pc.Id, CheckedChats);
            var checkedChats = ReadCheckedChats(preferences, preference);
            foreach (var chat in chats.Where(chat => chat.Updated >= since).OrderBy(chat => chat.Updated))
            {
                run.Token.ThrowIfCancellationRequested();
                if (!IsCurrentPc()) return;
                var tag = JsonSerializer.Serialize(chat.Key);
                checkedChats.TryGetValue(tag, out var previous);
                if (previous != null && chat.Updated <= previous.Updated) continue;
                var history = await client.RequestAsync(new("history", chat.Key), run.Token);
                if (history.Error != null || history.Messages is not { } messages) continue;
                run.Token.ThrowIfCancellationRequested();
                if (!IsCurrentPc() || preferences.GetLong(EnabledSince, 0) != enabledAt || !CanNotify(this)) return;

                var lastReply = previous?.LatestReply ?? since;
                var reply = messages.Where(message => message.Role == "PersonaBot" &&
                    message.Time > lastReply && !string.IsNullOrWhiteSpace(message.Text))
                    .MaxBy(message => message.Time);
                if (reply != null) PostReply(this, pc.Id, chat, tag, reply.Text);

                checkedChats[tag] = new ChatCheck(chat.Updated, reply?.Time ?? lastReply);
                var retained = checkedChats.OrderByDescending(item => item.Value.Updated).Take(500)
                    .ToDictionary(item => item.Key, item => item.Value);
                preferences.Edit()!.PutString(preference, JsonSerializer.Serialize(retained))!.Apply();
            }

            bool IsCurrentPc() => PcPairingPreferences.Read(preferences).Active is { } active && active.Id == pc.Id && active.Device == pc.Device;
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

    private static Dictionary<string, ChatCheck> ReadCheckedChats(ISharedPreferences preferences, string key)
    {
        try
        {
            return preferences.GetString(key, null) is { } value
                ? JsonSerializer.Deserialize<Dictionary<string, ChatCheck>>(value) ?? []
                : [];
        }
        catch (JsonException) { return []; }
    }

    internal static void PostReply(Context context, string pcId, CompanionChat chat, string chatTag, string reply)
    {
        if (context.GetSystemService(NotificationService) is not NotificationManager manager) return;
        var tag = $"{pcId}:{chatTag}";
        Loc.SetSystemLanguage(context.Resources?.Configuration?.Locales.Get(0)?.ToLanguageTag());
        Loc.Configure(null);
        using var channel = new NotificationChannel(ChannelId, Loc.Text("Reply notifications"), NotificationImportance.Default);
        manager.CreateNotificationChannel(channel);
        using var intent = new Intent(context, typeof(MainActivity));
        intent.SetAction(OpenReplyAction);
        intent.SetData(global::Android.Net.Uri.FromParts("personabot", tag, null));
        intent.SetFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        intent.PutExtra("pc", pcId);
        intent.PutExtra("machine", chat.Key.MachineId);
        intent.PutExtra("persona", chat.Key.PersonaId);
        intent.PutExtra("chat", chat.Key.ChatId);
        using var pending = PendingIntent.GetActivity(context, 0, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var builder = new Notification.Builder(context, ChannelId);
        using var notification = builder
            .SetSmallIcon(AndroidCompanion.Resource.Drawable.reply_notification)!
            .SetContentTitle(Loc.Format("New reply from {0}", chat.Persona))!
            .SetContentText(ReplySpeechText.NotificationPreview(reply))!
            .SetContentIntent(pending)!
            .SetAutoCancel(true)!
            .SetVisibility(NotificationVisibility.Private)!
            .SetCategory(Notification.CategoryMessage)!
            .Build();
        manager.Notify(tag, NotificationId, notification);
    }

    internal static void ClearDemoReply(Context context) =>
        (context.GetSystemService(NotificationService) as NotificationManager)?.Cancel($"{CompanionDemo.NotificationSource}:sample", NotificationId);
}
