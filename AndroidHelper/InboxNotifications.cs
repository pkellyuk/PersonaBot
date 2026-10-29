using System.Text.Json;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Automaton.Core.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>Application-owned inbox alerts; never holds an Activity. All state is confined to the main looper.</summary>
public sealed class InboxNotifications : IDisposable
{
    private const string ChannelId = "automaton_director_inbox";
    private const string OpenAction = "com.automaton.androidhelper.OPEN_INBOX_ITEM";
    private const string DeviceExtra = "inbox_device";
    private const string ItemExtra = "inbox_item";
    private const string ChatExtra = "inbox_chat";
    private const string NameExtra = "inbox_chat_name";
    private readonly Context _context;
    private readonly DirectorInboxClient _inbox;
    private readonly DirectorSlaveClient _client;
    private readonly NotificationManager _manager;
    private readonly ISharedPreferences _preferences;
    private readonly Handler _ui = new(Looper.MainLooper!);
    private readonly HashSet<string> _marking = new(StringComparer.Ordinal);
    private readonly SavedState _saved;
    private bool _disposed;

    public sealed class SavedState
    {
        public InboxNotificationState Notifications { get; set; } = new();
        public Dictionary<string, HashSet<string>> PendingReads { get; set; } = new(StringComparer.Ordinal);
    }

    public InboxNotifications(Context context, DirectorInboxClient inbox, DirectorSlaveClient client)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(inbox);
        ArgumentNullException.ThrowIfNull(client);
        _context = context.ApplicationContext ?? context;
        _inbox = inbox;
        _client = client;
        _manager = (NotificationManager)(_context.GetSystemService(Context.NotificationService)
            ?? throw new InvalidOperationException("Notification manager unavailable."));
        _preferences = _context.GetSharedPreferences("director_inbox_notifications", FileCreationMode.Private)!;
        try
        {
            _saved = JsonSerializer.Deserialize<SavedState>(_preferences.GetString("state", "{}") ?? "{}") ?? new();
        }
        catch (JsonException)
        {
            _saved = new();
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            _manager.CreateNotificationChannel(new NotificationChannel(ChannelId, "Inbox", NotificationImportance.Default)
            {
                Description = "Questions and alerts from your Automaton devices"
            });
        }

        _inbox.SnapshotReceived += OnSnapshot;
    }

    private static string Tag(string device, string item) => "inbox:" + JsonSerializer.Serialize(new[] { device, item });

    private void Save()
    {
        // Commit before leaving the handler, so a process restart retains the deduplication history.
        using var editor = _preferences.Edit();
        editor?.PutString("state", JsonSerializer.Serialize(_saved));
        editor?.Commit();
    }

    private void OnSnapshot(string device, IReadOnlyList<DirectorInboxEntry> entries)
    {
        _ui.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                var allowed = _manager.AreNotificationsEnabled()
                    && (!OperatingSystem.IsAndroidVersionAtLeast(33)
                        || _context.CheckSelfPermission(Manifest.Permission.PostNotifications) == Permission.Granted)
                    && (!OperatingSystem.IsAndroidVersionAtLeast(26)
                        || _manager.GetNotificationChannel(ChannelId)?.Importance != NotificationImportance.None);
                var changes = _saved.Notifications.Reconcile(device, entries, allowed);
                foreach (var id in changes.Removed)
                {
                    _manager.Cancel(Tag(device, id), 0);
                }

                foreach (var entry in changes.Added)
                {
                    // An item tapped before its host could be reached must not alert again.
                    if (!_saved.PendingReads.TryGetValue(device, out var pending) || !pending.Contains(entry.Id))
                    {
                        try
                        {
                            Post(device, entry);
                        }
                        catch (Exception ex)
                        {
                            // Permission can be revoked between checking and posting. Retry on a later snapshot.
                            var state = _saved.Notifications.Devices[device];
                            state.Seen.Remove(entry.Id);
                            state.Active.Remove(entry.Id);
                            AutomatonDebug.LogWarning($"InboxNotifications: could not post: {ex.Message}");
                        }
                    }
                }

                if (_saved.PendingReads.TryGetValue(device, out var reads))
                {
                    var unread = entries.Where(e => string.Equals(e.Status, "Unread", StringComparison.OrdinalIgnoreCase))
                        .Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
                    reads.RemoveWhere(id => !unread.Contains(id));
                    foreach (var id in reads.ToList())
                    {
                        SendRead(device, id);
                    }
                }

                Save();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"InboxNotifications: snapshot failed: {ex.Message}");
            }
        });
    }

    private void Post(string device, DirectorInboxEntry entry)
    {
        var tag = Tag(device, entry.Id);
        var intent = new Intent(_context, string.IsNullOrWhiteSpace(entry.ChatId) ? typeof(InboxActivity) : typeof(ChatActivity))
            .SetAction(OpenAction)
            .SetData(Android.Net.Uri.Parse("automaton-inbox://item/" + System.Uri.EscapeDataString(tag)))
            .PutExtra(DeviceExtra, device)
            .PutExtra(ItemExtra, entry.Id)
            .PutExtra(ChatExtra, entry.ChatId ?? string.Empty)
            .PutExtra(NameExtra, entry.ChatName ?? string.Empty)
            .SetFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        var tap = PendingIntent.GetActivity(_context, 0, intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        var deviceName = _client.Devices.FirstOrDefault(d => d.DeviceId == device)?.DeviceName ?? device;
        var source = string.IsNullOrWhiteSpace(entry.ChatName) ? deviceName : $"{deviceName} · {entry.ChatName}";
#pragma warning disable CA1422, CS0618
        var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(_context, ChannelId)
            : new Notification.Builder(_context);
        using var notification = builder
            .SetSmallIcon(Resource.Drawable.appicon_status)!
            .SetContentTitle(string.IsNullOrWhiteSpace(entry.Title) ? "Automaton Inbox" : entry.Title)!
            .SetContentText(entry.Message)!
            .SetSubText(source)!
            .SetStyle(new Notification.BigTextStyle().BigText(entry.Message))!
            .SetVisibility(NotificationVisibility.Private)!
            .SetCategory(Notification.CategoryMessage)!
            .SetAutoCancel(true)!
            .SetOnlyAlertOnce(true)!
            .SetContentIntent(tap)!
            .Build();
#pragma warning restore CA1422, CS0618
        _manager.Notify(tag, 0, notification);
    }

    public void QueueRead(string device, string id)
    {
        _ui.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (!_saved.PendingReads.TryGetValue(device, out var reads))
            {
                reads = new HashSet<string>(StringComparer.Ordinal);
                _saved.PendingReads[device] = reads;
            }

            reads.Add(id);
            _manager.Cancel(Tag(device, id), 0);
            Save();
            SendRead(device, id);
        });
    }

    private async void SendRead(string device, string id)
    {
        var key = Tag(device, id);
        if (!_client.IsConnected || !_marking.Add(key))
        {
            return;
        }

        try
        {
            await _inbox.MarkAsync(new DirectorInboxItem
            {
                DeviceId = device,
                DeviceName = device,
                Entry = new DirectorInboxEntry { Id = id }
            }, DirectorInboxActions.Read);
        }
        finally
        {
            _marking.Remove(key);
        }
    }

    /// <summary>Consume each tap once, including delivery to an existing SingleTop chat activity.</summary>
    public static void HandleOpen(Activity activity, Intent? intent)
    {
        if (intent?.Action != OpenAction)
        {
            return;
        }

        intent.SetAction(null);
        var device = intent.GetStringExtra(DeviceExtra);
        var id = intent.GetStringExtra(ItemExtra);
        if (string.IsNullOrWhiteSpace(device) || string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        DirectorApp.Notifications(activity).QueueRead(device, id);
        var chat = intent.GetStringExtra(ChatExtra);
        if (string.IsNullOrWhiteSpace(chat))
        {
            if (activity is not InboxActivity)
            {
                activity.StartActivity(new Intent(activity, typeof(InboxActivity)));
            }
            return;
        }

        var settings = DirectorApp.Settings(activity);
        settings.ChatDeviceId = device;
        settings.ChatStateId = chat;
        settings.ChatName = intent.GetStringExtra(NameExtra) ?? string.Empty;
    }

    public void Dispose()
    {
        _disposed = true;
        _inbox.SnapshotReceived -= OnSnapshot;
    }
}
