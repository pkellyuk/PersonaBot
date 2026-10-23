using System;
using System.Collections.Generic;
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
/// The Chats screen (XADVPS.md §2.1): every Automaton device that shares its chats, each with its
/// projects and threads, most recently used first - a screen of its own rather than squeezed onto
/// the main one. Tapping a chat makes it Chat mode's chat and returns to it. The trees are the
/// ones each device publishes; RELAY replays the latest of each when the phone connects.
/// </summary>
[Activity(
    Label = "Chats",
    Theme = "@style/Theme.Automaton.Neon",
    Icon = "@mipmap/appicon",
    Exported = false,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout)]
public class ChatsActivity : Activity
{
    private const int PaddingDip = 12;

    private DirectorChatClient? _chat;
    private LinearLayout? _list;
    private TextView? _empty;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        AutomatonDebug.LogInfo("ChatsActivity.OnCreate: Entry");
        base.OnCreate(savedInstanceState);
        SetContentView(BuildLayout());
        AutomatonDebug.LogInfo("ChatsActivity.OnCreate: Exit");
    }

    protected override void OnResume()
    {
        base.OnResume();
        _chat = DirectorApp.Chat(this);
        _chat.DevicesChanged += OnDevicesChanged;
        _ = _chat.RequestTreesAsync();
        Render();
    }

    protected override void OnPause()
    {
        if (_chat != null)
        {
            _chat.DevicesChanged -= OnDevicesChanged;
        }

        base.OnPause();
    }

    private void OnDevicesChanged() => RunOnUiThread(Render);

    private View BuildLayout()
    {
        var padding = NeonTheme.Dip(this, PaddingDip);
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.Background = NeonTheme.PageBackground();
        root.SetPadding(padding, padding, padding, padding);
        root.SetOnApplyWindowInsetsListener(new SystemBarPadding(padding));

        root.AddView(NeonTheme.Heading(this, "Chats", NeonTheme.Magenta, 20f));
        root.AddView(NeonTheme.Rule(this, NeonTheme.Magenta));

        _empty = NeonTheme.Label(this, "Waiting for Automaton devices to share their chats…");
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
        if (_chat == null || _list == null || _empty == null)
        {
            return;
        }

        var settings = DirectorApp.Settings(this);
        var devices = _chat.Devices;
        _list.RemoveAllViews();
        _empty.Visibility = devices.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
        var padding = NeonTheme.Dip(this, PaddingDip);

        foreach (var device in devices)
        {
            var headingRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            headingRow.SetGravity(GravityFlags.CenterVertical);
            headingRow.SetPadding(0, padding, 0, padding / 3);
            var heading = NeonTheme.Heading(this, device.DeviceName, NeonTheme.Cyan, 16f);
            heading.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
            headingRow.AddView(heading);
            headingRow.AddView(NewChatButton(device, settings));
            _list.AddView(headingRow);

            // Projects in the order their newest chat was used; chats newest first within each.
            var byProject = device.Tree.Threads
                .GroupBy(t => string.IsNullOrWhiteSpace(t.ProjectName) ? "(no project)" : t.ProjectName)
                .Select(g => (Project: g.Key, Threads: g.OrderByDescending(t => When(t.LastModifiedAt)).ToList()))
                .OrderByDescending(p => p.Threads.Count == 0 ? DateTime.MinValue : When(p.Threads[0].LastModifiedAt))
                .ToList();

            if (byProject.Count == 0)
            {
                _list.AddView(NeonTheme.Label(this, "No chats yet."));
            }

            foreach (var (project, threads) in byProject)
            {
                var projectLabel = NeonTheme.Label(this, project.ToUpperInvariant());
                projectLabel.SetPadding(0, padding / 2, 0, padding / 4);
                _list.AddView(projectLabel);

                foreach (var thread in threads)
                {
                    _list.AddView(ThreadRow(device, thread, settings, padding));
                }
            }
        }
    }

    /// <summary>
    /// New chat on this device (XADVPS.md §2.2): back to Chat mode with the device chosen and no
    /// chat yet; the first message makes the chat, in this phone's "Phone - &lt;name&gt;" project.
    /// </summary>
    private View NewChatButton(DirectorChatDevice device, DirectorSettings settings)
    {
        var button = NeonTheme.StylePill(this, new Button(this) { Text = "+ New chat" }, NeonTheme.Magenta, 12f);
        button.Click += (_, _) =>
        {
            AutomatonDebug.LogInfo($"ChatsActivity: new chat on '{device.DeviceName}' ({device.DeviceId})");
            settings.ChatDeviceId = device.DeviceId;
            settings.ChatStateId = string.Empty;
            settings.ChatName = string.Empty;
            Finish();
        };
        return button;
    }

    private View ThreadRow(DirectorChatDevice device, ChatTreeThread thread, DirectorSettings settings, int padding)
    {
        var current = string.Equals(settings.ChatDeviceId, device.DeviceId, StringComparison.Ordinal) &&
                      string.Equals(settings.ChatStateId, thread.Id, StringComparison.Ordinal);
        var row = new LinearLayout(this) { Orientation = Orientation.Vertical, Clickable = true };
        row.Background = NeonTheme.PanelBox(this, current ? NeonTheme.Magenta : NeonTheme.Dim, 8f, high: current);
        row.SetPadding(padding, padding / 2, padding, padding / 2);
        var rowParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        rowParams.SetMargins(0, padding / 4, 0, padding / 4);
        row.LayoutParameters = rowParams;

        var name = new TextView(this) { Text = string.IsNullOrWhiteSpace(thread.Name) ? "(untitled)" : thread.Name, TextSize = 15f };
        name.SetTextColor(NeonTheme.Ink);
        row.AddView(name);

        var when = When(thread.LastModifiedAt);
        if (when > DateTime.MinValue)
        {
            var age = NeonTheme.Label(this, Ago(when));
            age.TextSize = 11f;
            row.AddView(age);
        }

        row.Click += (_, _) =>
        {
            AutomatonDebug.LogInfo($"ChatsActivity: chose '{thread.Name}' ({thread.Id}) on '{device.DeviceName}'");
            settings.ChatDeviceId = device.DeviceId;
            settings.ChatStateId = thread.Id;
            settings.ChatName = thread.Name;
            Finish();
        };
        return row;
    }

    private static DateTime When(string? text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var when)
            ? when
            : DateTime.MinValue;

    private static string Ago(DateTime utc)
    {
        var age = DateTime.UtcNow - utc;
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours} h ago"
            : age.TotalDays < 30 ? $"{(int)age.TotalDays} d ago"
            : utc.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }
}
