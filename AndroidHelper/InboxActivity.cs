using System;
using System.Globalization;
using System.Linq;
using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;
using Automaton.Core.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// The Inbox (XADVPS.md §0f): every desktop's Inbox merged, newest first - questions a chat asked,
/// calendar tasks that failed or need input - each tagged with its device. Tapping one opens its
/// chat on the Chat screen and marks it read; Read and Archive do just that on its own device.
/// The screen the Director had, one swipe left of the Chat screen.
/// </summary>
[Activity(
    Label = "Inbox",
    Theme = "@style/Theme.Automaton.Neon",
    Icon = "@mipmap/appicon",
    Exported = false,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout)]
public class InboxActivity : Activity
{
    private const int PaddingDip = 12;

    /// <summary>A message longer than this many lines is cut, with the rest a tap away in its chat.</summary>
    private const int MessageLines = 6;

    private DirectorInboxClient? _inbox;
    private LinearLayout? _list;
    private TextView? _heading;
    private TextView? _empty;
    private PageNavigator? _pages;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        AutomatonDebug.LogInfo("InboxActivity.OnCreate: Entry");
        base.OnCreate(savedInstanceState);
        InboxNotifications.HandleOpen(this, Intent);
        SetContentView(BuildLayout());
        _pages = new PageNavigator(this, DirectorPage.Inbox);
        AutomatonDebug.LogInfo("InboxActivity.OnCreate: Exit");
    }

    protected override void OnNewIntent(Android.Content.Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        InboxNotifications.HandleOpen(this, intent);
    }

    protected override void OnResume()
    {
        AutomatonDebug.LogInfo("InboxActivity.OnResume: Entry");
        base.OnResume();
        _pages?.Reset();
        _inbox = DirectorApp.Inbox(this);
        _inbox.Changed += OnInboxChanged;
        // A notification can be the first entry point after Android reclaimed the process.
        DirectorConnectionService.Ensure(this);
        _ = _inbox.RequestAsync();
        Render();
        AutomatonDebug.LogInfo("InboxActivity.OnResume: Exit");
    }

    protected override void OnPause()
    {
        if (_inbox != null)
        {
            _inbox.Changed -= OnInboxChanged;
        }

        _pages?.Snapshot();
        base.OnPause();
    }

    /// <summary>Back: to the Chat screen.</summary>
    public override void OnBackPressed()
    {
        if (_pages?.Back() != true)
        {
            base.OnBackPressed();
        }
    }

    public override bool DispatchTouchEvent(MotionEvent? e) =>
        _pages != null ? _pages.Dispatch(e, ev => base.DispatchTouchEvent(ev)) : base.DispatchTouchEvent(e);

    private void OnInboxChanged() => RunOnUiThread(Render);

    private View BuildLayout()
    {
        var padding = NeonTheme.Dip(this, PaddingDip);
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.Background = NeonTheme.PageBackground();
        root.SetPadding(padding, padding, padding, padding);
        root.SetOnApplyWindowInsetsListener(new SystemBarPadding(padding));

        root.AddView(PageNavigator.Indicator(this, DirectorPage.Inbox));
        _heading = NeonTheme.Heading(this, "Inbox", NeonTheme.Magenta, 20f);
        root.AddView(_heading);
        root.AddView(NeonTheme.Rule(this, NeonTheme.Magenta));

        _empty = NeonTheme.Label(this, "Nothing waiting. Questions from chats and calendar tasks that need you appear here.");
        _empty.SetPadding(0, padding, 0, padding);
        root.AddView(_empty);

        var scroll = new ScrollView(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f)
        };
        _list = new LinearLayout(this) { Orientation = Orientation.Vertical };
        scroll.AddView(_list);
        root.AddView(scroll);
        return root;
    }

    private void Render()
    {
        if (_inbox == null || _list == null || _empty == null || _heading == null)
        {
            return;
        }

        var items = _inbox.Items;
        var unread = items.Count(i => i.IsUnread);
        _heading.Text = unread > 0 ? $"Inbox · {unread} unread" : "Inbox";
        _empty.Visibility = items.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
        _list.RemoveAllViews();

        var padding = NeonTheme.Dip(this, PaddingDip);
        foreach (var item in items)
        {
            _list.AddView(ItemCard(item, padding));
        }

        AutomatonDebug.Log($"InboxActivity.Render: {items.Count} item(s), {unread} unread");
    }

    private View ItemCard(DirectorInboxItem item, int padding)
    {
        var entry = item.Entry;
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical, Clickable = true };
        card.Background = NeonTheme.PanelBox(this, item.IsUnread ? NeonTheme.Magenta : NeonTheme.Dim, 8f, high: item.IsUnread);
        card.SetPadding(padding, padding / 2, padding, padding / 2);
        var cardParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        cardParams.SetMargins(0, padding / 3, 0, padding / 3);
        card.LayoutParameters = cardParams;

        // Where and when: the device, the chat, how long ago.
        var where = string.IsNullOrWhiteSpace(entry.ChatName) ? item.DeviceName : $"{item.DeviceName} · {entry.ChatName}";
        var meta = NeonTheme.Label(this, $"{where} · {Ago(item.CreatedUtc)}");
        meta.TextSize = 11f;
        card.AddView(meta);

        if (!string.IsNullOrWhiteSpace(entry.Title))
        {
            var title = new TextView(this) { Text = entry.Title, TextSize = 15f };
            title.SetTextColor(item.IsUnread ? NeonTheme.Ink : NeonTheme.Dim);
            card.AddView(title);
        }

        var message = new TextView(this) { Text = entry.Message, TextSize = 13f };
        message.SetTextColor(NeonTheme.Ink);
        message.SetMaxLines(MessageLines);
        message.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        card.AddView(message);

        if (entry.Options.Count > 0)
        {
            var options = NeonTheme.Label(this, "Answers: " + string.Join("  ·  ", entry.Options));
            options.TextSize = 11f;
            card.AddView(options);
        }

        // Read and Archive, on the item's own device.
        var actions = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        actions.SetGravity(GravityFlags.End);
        actions.SetPadding(0, padding / 3, 0, 0);
        if (item.IsUnread)
        {
            var read = NeonTheme.StylePill(this, new Button(this) { Text = "Read" }, NeonTheme.Cyan, 11f);
            read.Click += (_, _) => _ = _inbox?.MarkAsync(item, DirectorInboxActions.Read);
            actions.AddView(read);
        }

        var archive = NeonTheme.StylePill(this, new Button(this) { Text = "Archive" }, NeonTheme.Violet, 11f);
        archive.Click += (_, _) => _ = _inbox?.MarkAsync(item, DirectorInboxActions.Archive);
        actions.AddView(archive);
        card.AddView(actions);

        card.Click += (_, _) => OpenChat(item);
        return card;
    }

    /// <summary>Opens the item's chat on the Chat screen, and marks the item read.</summary>
    private void OpenChat(DirectorInboxItem item)
    {
        AutomatonDebug.LogInfo($"InboxActivity.OpenChat: '{item.Entry.Title}' on {item.DeviceName}, chat {item.Entry.ChatId}");
        if (item.IsUnread)
        {
            _ = _inbox?.MarkAsync(item, DirectorInboxActions.Read);
        }

        if (string.IsNullOrWhiteSpace(item.Entry.ChatId))
        {
            Toast.MakeText(this, "This one did not come from a chat.", ToastLength.Short)?.Show();
            return;
        }

        var settings = DirectorApp.Settings(this);
        settings.ChatDeviceId = item.DeviceId;
        settings.ChatStateId = item.Entry.ChatId;
        settings.ChatName = item.Entry.ChatName ?? string.Empty;
        if (_pages?.Back() != true)
        {
            Finish();
        }
    }

    private static string Ago(DateTime utc)
    {
        if (utc == DateTime.MinValue)
        {
            return "some time ago";
        }

        var age = DateTime.UtcNow - utc;
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours} h ago"
            : age.TotalDays < 30 ? $"{(int)age.TotalDays} d ago"
            : utc.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }
}
