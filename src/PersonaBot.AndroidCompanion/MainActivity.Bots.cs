using System.Text.Json;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private string? _botId;
    private IReadOnlyList<CompanionBot> _bots = [];
    private IReadOnlyList<CompanionChat> _chats = [];
    private bool _hasOverview;
    private bool _supportsNewChat;
    private bool _supportsChatCommands;
    private PopupWindow? _botPopup;
    private readonly Dictionary<string, Bitmap?> _botAvatars = [];

    private void ApplyOverview(ICompanionClient client, CompanionReply overview)
    {
        if (!ReferenceEquals(client, _client)) return;
        UpdateDirectory(client, overview.Directory);
        _hasOverview = true;
        _supportsNewChat = overview.SupportsNewChat;
        _supportsChatCommands = overview.SupportsChatCommands;
        _machines = overview.Machines ?? [];
        _chats = overview.Chats ?? [];
        _bots = (overview.Bots ?? []).Concat(_chats.Select(chat => new CompanionBot(chat.Key.PersonaId, chat.Persona,
                Avatar: chat.Key.PersonaId, Colour: chat.Colour)))
            .DistinctBy(bot => bot.Id).OrderBy(bot => bot.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private FrameLayout BotPicker(CompanionChat? chat = null)
    {
        var picker = new FrameLayout(this)
        {
            Clickable = true, Focusable = true, Background = Shape(Raised, Line)
        };
        UpdateBotPicker(picker, chat);
        picker.Click += (_, _) => ShowBotDropdown(picker);
        return picker;
    }

    private void UpdateBotPicker(FrameLayout picker, CompanionChat? chat = null)
    {
        var id = chat?.Key.PersonaId ?? _botId;
        var bot = _bots.FirstOrDefault(item => item.Id == id);
        var name = chat?.Persona ?? bot?.Name ?? (_botId == null ? Loc.Text("All bots") : Loc.Text("Choose bot"));
        var avatar = bot?.Avatar ?? id;
        var display = Loc.Format("Switch bot. Current bot: {0}", name);
        if (Equals(picker.Tag?.ToString(), $"{display}|{avatar}")) return;
        picker.Tag = new Java.Lang.String($"{display}|{avatar}");
        picker.ContentDescription = display;
        picker.RemoveAllViews();
        var icon = new ImageView(this);
        if (GetBotAvatar(avatar) is { } image) icon.SetImageBitmap(image);
        else icon.SetImageResource(AndroidCompanion.Resource.Drawable.personabot_icon);
        icon.SetScaleType(ImageView.ScaleType.FitCenter);
        picker.AddView(icon, new FrameLayout.LayoutParams(Dp(34), Dp(34), GravityFlags.Center));
        var arrow = Label("▾", 12, Accent, bold: true);
        arrow.Gravity = GravityFlags.Center;
        arrow.SetPadding(0, 0, 0, 0);
        arrow.Background = Shape(Canvas, Line);
        picker.AddView(arrow, new FrameLayout.LayoutParams(Dp(15), Dp(15), GravityFlags.Bottom | GravityFlags.Right));
    }

    private async void ShowBotDropdown(View anchor)
    {
        if (_botPopup?.IsShowing == true) { _botPopup.Dismiss(); return; }
        if (_client is not { } client || _page is not { } page) return;
        var token = page.Token;
        var list = Column();
        list.SetPadding(Dp(6), Dp(6), Dp(6), Dp(6));
        var title = Label(Loc.Text("Personas"), 13, Muted, bold: true);
        title.SetPadding(Dp(8), Dp(3), 0, Dp(6));
        list.AddView(title);
        var scroll = new ScrollView(this);
        scroll.AddView(list);
        var width = Math.Min(_body.Width - Dp(28), Math.Max(anchor.Width, Dp(268)));
        var height = Math.Min(Dp(390), Dp(45 + (_bots.Count + 1) * 58));
        var popup = new PopupWindow(scroll, width, height, true)
        {
            OutsideTouchable = true, Elevation = Dp(12)
        };
        popup.SetBackgroundDrawable(Shape(Surface, Line));
        void AddChoice(CompanionBot? bot)
        {
            var id = bot?.Id;
            var selected = id == _botId;
            var row = new LinearLayout(this)
            {
                Clickable = true, Focusable = true,
                Background = Shape(selected ? SelectedSurface : Surface, selected ? Accent : Surface)
            };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetMinimumHeight(Dp(54));
            var working = _chats.Count(chat => chat.Key.PersonaId == id && chat.RunStatus == "Working");
            var subtitle = bot == null ? Loc.Text("Chats across personas") : bot.Tagline;
            if (working > 0) subtitle = string.IsNullOrWhiteSpace(subtitle) ? Loc.Format("{0} working", working) : Loc.Format("{0} · {1} working", subtitle, working);
            row.SetPadding(Dp(8), Dp(4), Dp(8), Dp(4));
            AddBotRow(row, bot, bot?.Name ?? Loc.Text("All bots"), subtitle, selected ? "✓" : null);
            list.AddView(row, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(4) });
            row.Click += (_, _) =>
            {
                popup.Dismiss();
                SelectBot(id);
            };
        }

        void DrawChoices()
        {
            if (list.ChildCount > 1) list.RemoveViews(1, list.ChildCount - 1);
            AddChoice(null);
            foreach (var bot in _bots) AddChoice(bot);
        }
        DrawChoices();
        _botPopup = popup;
        popup.DismissEvent += (_, _) => { if (ReferenceEquals(_botPopup, popup)) _botPopup = null; };
        popup.ShowAsDropDown(anchor, 0, Dp(4), GravityFlags.Start);
        try
        {
            var overview = await client.RequestAsync(new("overview"), token);
            if (token.IsCancellationRequested || _botPopup != popup || overview.Error != null) return;
            var bots = _bots;
            var chats = _chats;
            ApplyOverview(client, overview);
            if (bots.SequenceEqual(_bots) && chats.SequenceEqual(_chats)) return;
            popup.Height = Math.Min(Dp(390), Dp(45 + (_bots.Count + 1) * 58));
            popup.Update();
            DrawChoices();
        }
        catch (Exception ex) when (IsConnectionFailure(ex)) { }
    }

    private void AddBotRow(LinearLayout row, CompanionBot? bot, string name, string? subtitle, string? tail)
    {
        var avatar = new ImageView(this);
        if (GetBotAvatar(bot?.Avatar ?? bot?.Id) is { } image) avatar.SetImageBitmap(image);
        else avatar.SetImageResource(AndroidCompanion.Resource.Drawable.personabot_icon);
        avatar.SetScaleType(ImageView.ScaleType.FitCenter);
        row.AddView(avatar, new LinearLayout.LayoutParams(Dp(36), Dp(36)) { RightMargin = Dp(9) });
        var words = Column();
        var label = Label(name, 15, bot?.Colour is { } colour ? PersonaColour(colour) : Ink, bold: true);
        label.SetMaxLines(1);
        label.Ellipsize = TextUtils.TruncateAt.End;
        words.AddView(label);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var detail = Label(subtitle, 12, Muted);
            detail.SetMaxLines(2);
            detail.Ellipsize = TextUtils.TruncateAt.End;
            words.AddView(detail);
        }
        row.AddView(words, new LinearLayout.LayoutParams(0, -2, 1));
        if (tail != null) row.AddView(Label(tail, 15, Accent, bold: true));
    }

    private Bitmap? GetBotAvatar(string? key)
    {
        if (string.IsNullOrEmpty(key) || !key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')) return null;
        if (_botAvatars.TryGetValue(key, out var cached)) return cached;
        try
        {
            using var stream = Assets!.Open($"avatars/{key}.png");
            using var options = new BitmapFactory.Options { InSampleSize = 2 };
            return _botAvatars[key] = BitmapFactory.DecodeStream(stream, null, options);
        }
        catch (Exception ex) when (ex is IOException or Java.IO.IOException)
        {
            return _botAvatars[key] = null;
        }
    }

    private void SelectBot(string? bot)
    {
        if (bot == _botId) return;
        _botId = bot;
        if (!InDemo && _pairings.ActiveId is { } pc)
            _preferences.Edit()!.PutString(SavedPcPairings.ChatPreference(pc, "selected-bot"), bot)!.Apply();
        _chatListOffset = 0;
        _saveScroll = null;
        if (bot != null && LastChat(bot) is { } previous) OpenChat(previous);
        else
        {
            _selected = null;
            Show(Tab.Chats);
        }
    }

    private CompanionChat? LastChat(string bot)
    {
        var key = ReadPcChat("last-chat-" + bot);
        return _chats.FirstOrDefault(chat => chat.Key == key && chat.Key.PersonaId == bot);
    }

    private void OpenChat(CompanionChat chat)
    {
        _selected = chat;
        _useMainDisplay = false;
        _restorePcChat = null;
        if (!InDemo && _pairings.ActiveId is { } pc)
        {
            var key = JsonSerializer.Serialize(chat.Key);
            _preferences.Edit()!.PutString(SavedPcPairings.ChatPreference(pc, "last-chat-" + chat.Key.PersonaId), key)!
                .PutString(SavedPcPairings.ChatPreference(pc, "last-open-chat"), key)!.Apply();
        }
        Show(Tab.Chats);
    }
}
