using Android.Text;
using Android.Graphics;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using Markdig;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private bool _screenChatExpanded;
    private Action? _screenChatImeChanged;

    private void AddScreenChat(FrameLayout layer, CompanionClient client, CompanionChat? chat, CancellationToken page)
    {
        var card = Card();
        card.Background = Shape(Color.Argb(220, Surface.R, Surface.G, Surface.B), Line);
        card.Clickable = true; // Gestures inside the panel belong to chat, including its empty areas.
        card.Elevation = Dp(4);
        var header = new LinearLayout(this);
        header.SetGravity(GravityFlags.CenterVertical);
        card.AddView(header);

        if (chat == null)
        {
            var handle = Label(Loc.Text("⠿  Chat"), 14, bold: true);
            header.AddView(handle, new LinearLayout.LayoutParams(0, -2, 1));
            var choose = ActionButton(Loc.Text("Choose chat"));
            choose.Click += (_, _) => Show(Tab.Chats);
            header.AddView(choose, new LinearLayout.LayoutParams(-2, Dp(42)));
            PlaceScreenChat(layer, card, handle, page);
            return;
        }

        var title = Label($"⠿  {chat.Title}", 13, bold: true);
        title.SetSingleLine(true);
        title.Ellipsize = TextUtils.TruncateAt.End;
        header.AddView(title, new LinearLayout.LayoutParams(0, -2, 1));
        var mic = HeaderButton("🎙", Loc.Text("Dictate one message"), 42);
        var live = HeaderButton(Loc.Text("Live"), Loc.Text("Start live voice"), 48);
        var toggle = HeaderButton("", "", 40);
        var voiceStatus = Label("", 12, Accent);
        voiceStatus.SetMaxLines(2);
        voiceStatus.Visibility = ViewStates.Gone;
        card.AddView(voiceStatus);

        var details = Column();
        var latest = Label(Loc.Text("Loading chat…"), 12, Muted);
        latest.SetMaxLines(2);
        latest.Ellipsize = TextUtils.TruncateAt.End;
        details.AddView(latest);
        var compose = new LinearLayout(this);
        compose.SetGravity(GravityFlags.CenterVertical);
        var drafts = _drafts;
        var composer = Field(Loc.Text("Message PersonaBot"), drafts.GetValueOrDefault(chat.Key, ""));
        composer.InputType = InputTypes.ClassText | InputTypes.TextFlagCapSentences;
        composer.SetSingleLine(true);
        composer.ImeOptions = ImeAction.Send | (ImeAction)ImeFlags.NoExtractUi;
        composer.SetPadding(Dp(8), Dp(4), Dp(8), Dp(4));
        compose.AddView(composer, new LinearLayout.LayoutParams(0, Dp(42), 1));
        var send = ActionButton(Loc.Text("Send"), primary: true);
        compose.AddView(send, new LinearLayout.LayoutParams(-2, Dp(42)) { LeftMargin = Dp(4) });
        AddSpaced(details, compose, 3);
        var status = Label("", 12, Muted);
        status.SetMaxLines(2);
        status.Visibility = ViewStates.Gone;
        details.AddView(status);
        var historyStatus = Label("", 12, Muted);
        details.AddView(historyStatus);
        historyStatus.Visibility = ViewStates.Gone;
        card.AddView(details);

        UpdateExpanded();
        PlaceScreenChat(layer, card, title, page);
        if (page.IsCancellationRequested) return;
        _screenChatImeChanged = UpdateTypingLayout;
        UpdateTypingLayout();
        toggle.Click += (_, _) =>
        {
            _screenChatExpanded = !_screenChatExpanded;
            if (!_screenChatExpanded) HideKeyboard(composer);
            UpdateExpanded();
        };
        mic.Click += (_, _) => { _screenChatExpanded = true; UpdateExpanded(); };
        UseChatVoice(client, chat, composer, mic, live, voiceStatus, page);
        composer.TextChanged += (_, _) => drafts[chat.Key] = composer.Text ?? "";
        bool sending = false;
        bool busy = chat.RunStatus != null;
        (string Text, Guid Id)? pending = null;
        composer.EditorAction += (_, action) =>
        {
            if (action.ActionId == ImeAction.Send && send.Enabled) action.Handled = send.PerformClick();
        };
        send.Click += async (_, _) =>
        {
            if (sending || page.IsCancellationRequested || composer.Text?.Trim() is not { Length: > 0 } message) return;
            if (message.Length > 4_000) { ShowStatus(Loc.Text("Keep the message under 4,000 characters.")); return; }
            if (ComposerCommands.Parse(message) != null) { ShowStatus(Loc.Text("Use the Chats screen for slash commands.")); return; }
            var id = pending is { } previous && previous.Text == message ? previous.Id : Guid.NewGuid();
            pending = (message, id);
            sending = true;
            send.Enabled = false;
            HideKeyboard(composer);
            try
            {
                var reply = await client.RequestAsync(new("send", chat.Key, Text: ComposerCommands.MessageText(message),
                    MessageId: id, StreamReplies: _streamReplies), page);
                if (page.IsCancellationRequested) return;
                if (reply.Error is { } error) { ShowStatus(error); return; }
                pending = null;
                if (composer.Text?.Trim() == message) composer.Text = "";
                ShowStatus(busy ? Loc.Text("Queued") : Loc.Text("Sent"));
            }
            catch (Exception ex) when (IsConnectionFailure(ex))
            {
                if (!page.IsCancellationRequested) ShowStatus(Loc.Text("Delivery unconfirmed. Tap Send or Queue to retry."));
            }
            finally { sending = false; if (!page.IsCancellationRequested) send.Enabled = true; }
        };
        CompanionMessage? shown = null;
        CompanionMessage? lastSpoken = null;
        var loaded = false;
        _ = RefreshAsync(client, new("history", chat.Key), page, reply =>
        {
            historyStatus.Text = "";
            busy = reply.RunStatus != null;
            send.Text = busy ? Loc.Text("Queue") : Loc.Text("Send");
            var response = reply.Messages?.LastOrDefault(item => item.Role == "PersonaBot");
            if (loaded && response != lastSpoken && response is { } newest)
                SayOnScreen(Markdown.ToPlainText(newest.Text, ChatMarkdown).Trim(), page);
            lastSpoken = response;
            loaded = true;
            var message = reply.Messages?.LastOrDefault(item => item.Role is "You" or "PersonaBot" or "Error");
            if (message == shown && latest.Text != Loc.Text("Loading chat…")) return;
            shown = message;
            latest.Text = message == null ? Loc.Text("No messages yet") :
                $"{RoleLabel(message.Role, chat.Persona)} · {Markdown.ToPlainText(message.Text, ChatMarkdown).Trim()}";
        }, historyStatus, TimeSpan.FromSeconds(3));
        historyStatus.TextChanged += (_, _) => UpdateTypingLayout();
        return;

        Button HeaderButton(string label, string description, int width)
        {
            var button = ActionButton(label);
            button.SetPadding(0, 0, 0, 0);
            button.ContentDescription = description;
            header.AddView(button, new LinearLayout.LayoutParams(Dp(width), Dp(42)) { LeftMargin = Dp(4) });
            return button;
        }

        void UpdateExpanded()
        {
            details.Visibility = _screenChatExpanded ? ViewStates.Visible : ViewStates.Gone;
            toggle.Text = _screenChatExpanded ? "⌄" : "⌃";
            toggle.ContentDescription = _screenChatExpanded ? Loc.Text("Collapse mini chat") : Loc.Text("Expand mini chat");
        }

        void ShowStatus(string text)
        {
            status.Text = text;
            UpdateTypingLayout();
        }

        void UpdateTypingLayout()
        {
            latest.Visibility = _keyboardOpen ? ViewStates.Gone : ViewStates.Visible;
            status.Visibility = !_keyboardOpen && !string.IsNullOrEmpty(status.Text) ? ViewStates.Visible : ViewStates.Gone;
            historyStatus.Visibility = !_keyboardOpen && !string.IsNullOrEmpty(historyStatus.Text) ? ViewStates.Visible : ViewStates.Gone;
        }
    }

    private void PlaceScreenChat(FrameLayout layer, View panel, View handle, CancellationToken page)
    {
        var positionX = Math.Clamp(_preferences.GetFloat("screen-chat-x", .5f), 0, 1);
        var positionY = Math.Clamp(_preferences.GetFloat("screen-chat-y", 1), 0, 1);
        var layout = new FrameLayout.LayoutParams(-1, -2, GravityFlags.Top | GravityFlags.Left);
        layer.AddView(panel, layout);
        layer.LayoutChange += (_, _) => Place();
        panel.LayoutChange += (_, _) => Place();
        if (page.IsCancellationRequested) return;
        _mascotAvoid = panel;
        handle.ContentDescription = Loc.Text("Drag to move mini chat");
        if (handle is TextView text)
        {
            text.SetMinimumHeight(Dp(42));
            text.Gravity = GravityFlags.CenterVertical;
        }
        var previousX = 0f;
        var previousY = 0f;
        handle.Touch += (_, touch) =>
        {
            if (touch.Event is not { } motion) return;
            touch.Handled = true;
            switch (motion.ActionMasked)
            {
                case MotionEventActions.Down:
                    previousX = motion.RawX;
                    previousY = motion.RawY;
                    break;
                case MotionEventActions.Move when !_keyboardOpen:
                    var (left, top, right, bottom) = Bounds();
                    var x = Math.Clamp(panel.TranslationX + motion.RawX - previousX, left, right);
                    var y = Math.Clamp(panel.TranslationY + motion.RawY - previousY, top, bottom);
                    if (right > left) positionX = (x - left) / (right - left);
                    if (bottom > top) positionY = (y - top) / (bottom - top);
                    previousX = motion.RawX;
                    previousY = motion.RawY;
                    Place();
                    PositionMascot();
                    break;
                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    _preferences.Edit()!.PutFloat("screen-chat-x", positionX)!.PutFloat("screen-chat-y", positionY)!.Apply();
                    break;
            }
        };

        (float Left, float Top, float Right, float Bottom) Bounds()
        {
            var gap = Dp(5);
            var bottom = Math.Max(0, layer.Height - panel.Height - gap);
            return (gap, Math.Min(gap, bottom), Math.Max(gap, layer.Width - panel.Width - gap), bottom);
        }

        void Place()
        {
            if (layer.Width <= 0) return;
            var width = Math.Max(1, _keyboardOpen ? layer.Width - Dp(16)
                : Math.Min(layer.Width - Dp(16), Math.Clamp((int)(layer.Width * .82f), Dp(230), Dp(290))));
            if (layout.Width != width) { layout.Width = width; panel.LayoutParameters = layout; }
            var (left, top, right, bottom) = Bounds();
            panel.TranslationX = left + (right - left) * positionX;
            panel.TranslationY = _keyboardOpen ? bottom : top + (bottom - top) * positionY;
        }
    }
}
