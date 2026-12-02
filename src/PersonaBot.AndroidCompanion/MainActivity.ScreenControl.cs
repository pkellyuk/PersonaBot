using System.Threading.Channels;
using Android.App;
using Android.Views;
using Android.Widget;
using AndroidHelper;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private sealed class ScreenControl
    {
        private readonly MainActivity _activity;
        private readonly ICompanionClient _client;
        private readonly VpsTouchpadView _viewer;
        private readonly TextView _status;
        private readonly CancellationToken _page;
        private readonly Button _toggle;
        private readonly Button _keyboard;
        private (CompanionChatKey? Chat, string Machine)? _display;
        private CancellationTokenSource? _lease;
        private ChannelWriter<CompanionInput>? _input;
        private AlertDialog? _typing;
        public int Width { get; set; }
        public int Height { get; set; }

        public ScreenControl(MainActivity activity, ICompanionClient client, VpsTouchpadView viewer,
            TextView status, LinearLayout actions, CancellationToken page)
        {
            _activity = activity;
            _client = client;
            _viewer = viewer;
            _status = status;
            _page = page;
            _toggle = activity.ActionButton(Loc.Text("Take control"), primary: true);
            _toggle.Enabled = false;
            _keyboard = activity.ActionButton(Loc.Text("Keys"));
            _keyboard.Visibility = ViewStates.Gone;
            actions.AddView(_toggle, new LinearLayout.LayoutParams(0, activity.Dp(44), 1));
            actions.AddView(_keyboard, new LinearLayout.LayoutParams(-2, activity.Dp(44)) { LeftMargin = activity.Dp(6) });
            _toggle.Click += (_, _) =>
            {
                if (_lease != null) { _lease.Cancel(); return; }
                if (_display is { } display) _ = TakeAsync(display.Chat, display.Machine);
            };
            _keyboard.Click += (_, _) => ShowKeys();
            viewer.PointerSent += (x, y, buttons) => Send(new("pointer",
                Math.Clamp(x / (double)Math.Max(1, Width - 1), 0, 1),
                Math.Clamp(y / (double)Math.Max(1, Height - 1), 0, 1), buttons));
            viewer.WheelSent += (_, _, notches) => Send(new("scroll", Scroll: Math.Clamp(notches, -12, 12)));
        }

        public void SetDisplay(CompanionChatKey? chat, string machine, bool supportsControl)
        {
            if (_display == (chat, machine)) return;
            _display = (chat, machine);
            _status.Text = "";
            _toggle.Enabled = supportsControl;
            _toggle.Visibility = supportsControl ? ViewStates.Visible : ViewStates.Gone;
        }

        public void Disconnect()
        {
            _display = null;
            _toggle.Enabled = false;
            _lease?.Cancel();
        }

        private void Send(CompanionInput input)
        {
            if (_input is { } writer && !writer.TryWrite(input)) _lease?.Cancel();
        }

        private async Task TakeAsync(CompanionChatKey? chat, string machine)
        {
            using var lease = CancellationTokenSource.CreateLinkedTokenSource(_page);
            _lease = lease;
            var queue = Channel.CreateBounded<CompanionInput>(128);
            _toggle.Text = Loc.Text("Cancel");
            _status.Text = Loc.Text("Requesting control…");
            var status = "";
            try
            {
                await _client.ControlAsync(new("take-control", chat, machine), queue.Reader, () =>
                {
                    if (lease.IsCancellationRequested) return;
                    _input = queue.Writer;
                    _viewer.InControl = true;
                    _viewer.ContentDescription = Loc.Text("VM trackpad");
                    _toggle.Text = Loc.Text("Give back");
                    _keyboard.Visibility = ViewStates.Visible;
                    _status.Text = "";
                }, lease.Token);
            }
            catch (Exception ex) when (IsConnectionFailure(ex) || ex is InvalidOperationException)
            {
                if (!lease.IsCancellationRequested) status = ConnectionProblem(ex, Loc.Text("Could not keep screen control."));
            }
            finally
            {
                _input = null;
                _lease = null;
                if (!_page.IsCancellationRequested)
                {
                    _viewer.InControl = false;
                    _viewer.ContentDescription = Loc.Text("VM desktop, read only");
                    _toggle.Text = Loc.Text("Take control");
                    _toggle.Enabled = _display != null;
                    _keyboard.Visibility = ViewStates.Gone;
                    if (_display != null) _status.Text = status;
                }
                _typing?.Dismiss();
            }
        }

        private void ShowKeys()
        {
            if (_input == null) return;
            var panel = _activity.Column();
            panel.SetPadding(_activity.Dp(16), 0, _activity.Dp(16), 0);
            var text = _activity.Field(Loc.Text("Type into the VM"), "");
            text.SetFilters([new global::Android.Text.InputFilterLengthFilter(1_000)]);
            panel.AddView(text);
            var keys = new LinearLayout(_activity);
            foreach (var (label, key) in new[] { ("Esc", "escape"), ("Tab", "tab"), ("⌫", "backspace"), ("Enter", "enter") })
            {
                var button = _activity.ActionButton(label);
                keys.AddView(button, new LinearLayout.LayoutParams(0, _activity.Dp(44), 1));
                button.Click += (_, _) => Send(new("key", Text: key));
            }
            panel.AddView(keys);
            using var builder = _activity.Dialog();
            builder.SetTitle(Loc.Text("VM keyboard"));
            builder.SetView(panel);
            builder.SetPositiveButton(Loc.Text("Type text"), (_, _) =>
            {
                if (text.Text is { Length: > 0 } value) Send(new("text", Text: value));
            });
            builder.SetNegativeButton(Loc.Text("Close"), (_, _) => { });
            _typing = builder.Show();
        }
    }
}
