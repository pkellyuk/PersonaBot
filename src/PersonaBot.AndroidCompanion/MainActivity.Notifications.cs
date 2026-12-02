using Android;
using Android.Content;
using Android.Content.PM;
using Android.Provider;
using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private const int ReplyNotificationPermission = 74;
    private const int DemoNotificationPermission = 75;

    private View DemoNotificationSetting(CompanionDemo demo)
    {
        var send = ActionButton(Loc.Text("Send sample notification"));
        send.Enabled = demo.NotificationChat != null;
        send.Click += (_, _) =>
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
                CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
                RequestPermissions([Manifest.Permission.PostNotifications], DemoNotificationPermission);
            else if (!ReplyNotificationJob.CanNotify(this))
                OpenAndroidNotificationSettings();
            else
                SendDemoNotification();
        };
        return Card(Label(Loc.Text("Reply notifications"), 16, bold: true), send);
    }

    private void SendDemoNotification()
    {
        if (_client is CompanionDemo { NotificationChat: { } chat } && ReplyNotificationJob.CanNotify(this))
            ReplyNotificationJob.PostReply(this, CompanionDemo.NotificationSource, chat, "sample", "A sample reply is ready in the demo workspace.");
    }

    private View ReplyNotificationSetting()
    {
        var button = ActionButton(Loc.Text("Turn on reply notifications"));
        var status = Label("", 14, Muted);

        void Refresh()
        {
            var enabled = ReplyNotificationJob.IsEnabled(_preferences);
            var allowed = ReplyNotificationJob.CanNotify(this);
            button.Text = enabled ? Loc.Text("Turn off reply notifications") : Loc.Text("Turn on reply notifications");
            status.Text = enabled && !allowed
                ? Loc.Text("Android is blocking reply notifications.")
                : Loc.Text("Get an alert for new bot replies. Android decides when to check the paired PC.");
        }

        button.Click += (_, _) =>
        {
            if (ReplyNotificationJob.IsEnabled(_preferences))
                ReplyNotificationJob.Disable(this, _preferences);
            else if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
                CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
            {
                RequestPermissions([Manifest.Permission.PostNotifications], ReplyNotificationPermission);
                return;
            }
            else if (!ReplyNotificationJob.CanNotify(this))
            {
                OpenAndroidNotificationSettings();
                return;
            }
            else if (!ReplyNotificationJob.Enable(this, _preferences))
            {
                status.Text = Loc.Text("Android could not schedule reply notifications.");
                return;
            }
            Refresh();
        };
        Refresh();
        return Card(Label(Loc.Text("Reply notifications"), 16, bold: true), status, button);
    }

    private void OpenAndroidNotificationSettings() =>
        StartActivity(new Intent(Settings.ActionAppNotificationSettings)
            .PutExtra(Settings.ExtraAppPackage, PackageName));

    private void OnReplyNotificationPermissionResult(Permission[] grantResults)
    {
        if (_client == null) return;
        if (grantResults is [Permission.Granted])
        {
            if (!ReplyNotificationJob.Enable(this, _preferences))
                Toast.MakeText(this, Loc.Text("Android could not schedule reply notifications."), ToastLength.Long)?.Show();
            if (_tab == Tab.Settings && _page != null) Show(Tab.Settings);
        }
        else if (OperatingSystem.IsAndroidVersionAtLeast(33) && grantResults.Length > 0 &&
            !ShouldShowRequestPermissionRationale(Manifest.Permission.PostNotifications))
        {
            OpenAndroidNotificationSettings();
        }
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        _ = OpenNotificationChatAsync(intent);
    }

    private async Task OpenNotificationChatAsync(Intent? intent)
    {
        if (intent?.Action != ReplyNotificationJob.OpenReplyAction || _client is not { } client ||
            intent.GetStringExtra("pc") is not { } pc || pc != (InDemo ? CompanionDemo.NotificationSource : _pairings.ActiveId) ||
            _page?.Token is not { } token || intent.GetStringExtra("machine") is not { } machine ||
            intent.GetStringExtra("persona") is not { } persona || intent.GetStringExtra("chat") is not { } id)
            return;

        intent.RemoveExtra("chat");
        var key = new CompanionChatKey(machine, persona, id);
        var chat = _chats.FirstOrDefault(item => item.Key == key);
        if (chat == null)
        {
            try
            {
                var reply = await client.RequestAsync(new("overview"), token);
                if (token.IsCancellationRequested || client != _client) return;
                if (reply.Error == null)
                {
                    ApplyOverview(client, reply);
                    chat = _chats.FirstOrDefault(item => item.Key == key);
                }
            }
            catch (Exception ex) when (IsConnectionFailure(ex))
            {
                if (token.IsCancellationRequested) return;
            }
        }
        if (chat != null) OpenChat(chat);
        else
        {
            _selected = null;
            Show(Tab.Chats);
        }
    }
}
