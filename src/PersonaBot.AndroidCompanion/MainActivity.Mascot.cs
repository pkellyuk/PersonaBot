using Android.Animation;
using Android.App;
using Android.Text;
using Android.Views;
using Android.Widget;
using AndroidHelper;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private FrameLayout _mascotHost = null!;
    private MascotAvatar _mascot = null!;
    private View? _mascotAnchor;
    private View? _mascotAvoid;
    private MascotSpeechBubble _mascotSpeech = null!;
    private int _speechVersion;
    private ValueAnimator? _mascotFlight;
    private bool _mascotForeground;
    private bool? _mascotDeparture;
    private float _mascotX = 1, _mascotY = 1;
    private readonly int[] _mascotHostLocation = new int[2];
    private readonly int[] _mascotAnchorLocation = new int[2];

    private enum HelperMode { Helpful, Quiet, Off }

    private static string HelperLabel(HelperMode mode) => mode switch
    {
        HelperMode.Quiet => Loc.Text("Quiet"),
        HelperMode.Off => Loc.Text("Off"),
        _ => Loc.Text("Helpful")
    };
    private HelperMode _helperMode;

    private View WithMascot(LinearLayout content)
    {
        _helperMode = Enum.TryParse<HelperMode>(_preferences.GetString("helper-mode", null), out var mode) && Enum.IsDefined(mode)
            ? mode : _preferences.GetBoolean("mascot-flight", true) ? HelperMode.Quiet : HelperMode.Off;
        _mascotX = Math.Clamp(_preferences.GetFloat("mascot-x", 1), 0, 1);
        _mascotY = Math.Clamp(_preferences.GetFloat("mascot-y", 1), 0, 1);
        _mascotHost = new FrameLayout(this);
        _mascotHost.AddView(content, new FrameLayout.LayoutParams(-1, -1));
        _mascot = new MascotAvatar(this) { Visibility = ViewStates.Gone };
        _mascot.Click += (_, _) =>
        {
            if (_helperMode == HelperMode.Off || _client == null) return;
            if (_tab != Tab.Screen) Show(Tab.Screen);
            else _openHelper?.Invoke();
        };
        _mascot.Moved += MoveMascot;
        _mascot.MoveFinished += () => _preferences.Edit()!.PutFloat("mascot-x", _mascotX)!.PutFloat("mascot-y", _mascotY)!.Apply();
        _mascotHost.AddView(_mascot, new FrameLayout.LayoutParams(Dp(92), Dp(92)));
        _mascotSpeech = new MascotSpeechBubble(this, Raised, Dp(8))
        {
            Visibility = ViewStates.Gone,
            TextSize = 14,
            Ellipsize = TextUtils.TruncateAt.End,
            AccessibilityLiveRegion = AccessibilityLiveRegion.Polite
        };
        _mascotSpeech.SetMaxLines(4);
        _mascotSpeech.SetTextColor(Ink);
        _mascotSpeech.SetPadding(Dp(12), Dp(15), Dp(12), Dp(15));
        _mascotHost.AddView(_mascotSpeech, new FrameLayout.LayoutParams(Dp(208), -2));
        _mascotHost.ViewTreeObserver!.GlobalLayout += (_, _) => PositionMascot();
        return _mascotHost;
    }

    private View MascotSetting()
    {
        var choose = ActionButton(HelperLabel(_helperMode));
        choose.ContentDescription = Loc.Format("Helper bot mode, {0}", HelperLabel(_helperMode));
        choose.Click += (_, _) =>
        {
            var modes = Enum.GetValues<HelperMode>();
            using var dialog = Dialog();
            dialog.SetTitle(Loc.Text("Helper bot"));
            dialog.SetSingleChoiceItems(modes.Select(HelperLabel).ToArray(), (int)_helperMode, (sender, selection) =>
            {
                (sender as AlertDialog)?.Dismiss();
                _helperMode = modes[selection.Which];
                _preferences.Edit()!.PutString("helper-mode", _helperMode.ToString())!.Apply();
                StopMascotFlight();
                PositionMascot();
                Show(Tab.Settings);
            });
            dialog.Show();
        };
        return Card(Label(Loc.Text("Helper bot"), 16, bold: true),
            Label(_helperMode switch
            {
                HelperMode.Helpful => Loc.Text("Stays on screen and offers suggestions while you view a VM."),
                HelperMode.Quiet => Loc.Text("Stays in its corner until you tap Guide Me."),
                _ => Loc.Text("Hides the helper and its controls.")
            }, 13, Muted), choose);
    }

    private void SetMascotAnchor(View anchor, CancellationToken token)
    {
        if (!token.IsCancellationRequested) _mascotAnchor = anchor;
    }

    private (float MinX, float MinY, float MaxX, float MaxY)? MascotBounds()
    {
        var anchor = _mascotAnchor is { Width: > 0, Height: > 0 } current ? current : _pageHost;
        if (anchor is not { Width: > 0, Height: > 0 } || _mascotHost.Width == 0) return null;
        _mascotHost.GetLocationOnScreen(_mascotHostLocation);
        anchor.GetLocationOnScreen(_mascotAnchorLocation);
        var x = _mascotAnchorLocation[0] - _mascotHostLocation[0];
        var y = _mascotAnchorLocation[1] - _mascotHostLocation[1];
        var size = Dp(92);
        var maxX = Math.Max(0, _mascotHost.Width - size);
        var maxY = Math.Max(0, _mascotHost.Height - size);
        var left = Math.Clamp(x, 0, maxX);
        var top = Math.Clamp(y, 0, maxY);
        var bottom = y + anchor.Height;
        if (_mascotAvoid is { Visibility: ViewStates.Visible, Height: > 0 } overlay)
        {
            overlay.GetLocationOnScreen(_mascotAnchorLocation);
            var panelTop = _mascotAnchorLocation[1] - _mascotHostLocation[1];
            var panelBottom = panelTop + overlay.Height;
            if (bottom - panelBottom > Math.Max(size, panelTop - top)) top = Math.Min(panelBottom, maxY);
            else
            {
                bottom = Math.Min(bottom, panelTop);
                top = Math.Min(top, Math.Max(0, bottom - size));
            }
        }
        return (left, top, Math.Clamp(x + anchor.Width - size, left, maxX), Math.Clamp(bottom - size, top, maxY));
    }

    private void PositionMascot()
    {
        if (!_mascotForeground || _helperMode == HelperMode.Off)
        {
            _mascot.Visibility = ViewStates.Gone;
            _mascotSpeech.Visibility = ViewStates.Gone;
            return;
        }
        if (MascotBounds() is not { } bounds || _mascot.Dragging) return;
        var id = _selected?.Key.PersonaId ?? _botId;
        var bot = id == null ? null : _bots.FirstOrDefault(item => item.Id == id);
        _mascot.SetPersona(bot?.Avatar ?? id, _selected?.Colour ?? bot?.Colour);
        _mascot.Helpful = _helperMode == HelperMode.Helpful;
        var visible = _mascot.Visibility == ViewStates.Visible;
        _mascot.Visibility = ViewStates.Visible;
        var x = bounds.MinX + (bounds.MaxX - bounds.MinX) * _mascotX;
        var y = bounds.MinY + (bounds.MaxY - bounds.MinY) * _mascotY;
        if (_mascotDeparture is { } forward)
        {
            _mascotDeparture = null;
            if (visible && _helperMode == HelperMode.Helpful && ValueAnimator.AreAnimatorsEnabled())
            {
                AnimateMascot(x, y, forward);
                return;
            }
        }
        if (_mascotFlight == null)
        {
            _mascot.TranslationX = x;
            _mascot.TranslationY = y;
        }
        PositionMascotSpeech();
    }

    private void MoveMascot(float dx, float dy)
    {
        if (MascotBounds() is not { } bounds) return;
        StopMascotFlight();
        var x = Math.Clamp(_mascot.TranslationX + dx, bounds.MinX, bounds.MaxX);
        var y = Math.Clamp(_mascot.TranslationY + dy, bounds.MinY, bounds.MaxY);
        _mascot.TranslationX = x;
        _mascot.TranslationY = y;
        if (bounds.MaxX > bounds.MinX) _mascotX = (x - bounds.MinX) / (bounds.MaxX - bounds.MinX);
        if (bounds.MaxY > bounds.MinY) _mascotY = (y - bounds.MinY) / (bounds.MaxY - bounds.MinY);
        PositionMascotSpeech();
    }

    private void FlyMascot(bool forward)
    {
        if (_helperMode != HelperMode.Helpful || _mascot.Dragging) return;
        _mascotDeparture = forward;
        _mascotHost.Post(PositionMascot);
    }

    private void FlyMascotToDisplay(VpsTouchpadView viewer, CancellationToken page, double? x = null, double? y = null)
    {
        _mascotHost.Post(() =>
        {
            if (page.IsCancellationRequested || !ReferenceEquals(_screen, viewer) || _mascot.Dragging ||
                _mascot.Visibility != ViewStates.Visible || !ValueAnimator.AreAnimatorsEnabled() ||
                MascotBounds() is not { } bounds) return;
            using var point = viewer.PicturePoint(x ?? .5, y ?? .5);
            if (point == null) return;
            viewer.GetLocationOnScreen(_mascotAnchorLocation);
            var left = _mascotAnchorLocation[0] - _mascotHostLocation[0];
            var top = _mascotAnchorLocation[1] - _mascotHostLocation[1];
            var homeX = bounds.MinX + (bounds.MaxX - bounds.MinX) * _mascotX;
            var homeY = bounds.MinY + (bounds.MaxY - bounds.MinY) * _mascotY;
            var targetX = left + point.X - Dp(point.X < viewer.Width / 2f ? 20 : 72);
            var targetY = top + point.Y - Dp(51);
            AnimateMascot(homeX, homeY, forward: true,
                approach: (Math.Clamp(targetX, bounds.MinX, bounds.MaxX), Math.Clamp(targetY, bounds.MinY, bounds.MaxY)));
        });
    }

    private void AnimateMascot(float x, float y, bool forward, (float X, float Y)? approach = null)
    {
        StopMascotFlight();
        var fromX = _mascot.TranslationX;
        var fromY = _mascot.TranslationY;
        var bias = Math.Clamp((x + Dp(46) - _mascotHost.Width / 2f) * .65f, -Dp(85), Dp(85));
        var animation = ValueAnimator.OfFloat(0f, 1f)!;
        _mascotFlight = animation;
        animation.SetDuration(approach == null ? 900 : 1900);
        animation.Update += (_, _) =>
        {
            var t = animation.AnimatedFraction;
            var arc = MathF.Sin(MathF.PI * t);
            if (approach is { } target)
            {
                var travel = Math.Min(1, t < .5f ? t / .34f : (1 - t) / .34f);
                var startX = t < .5f ? fromX : x;
                var startY = t < .5f ? fromY : y;
                _mascot.TranslationX = startX + (target.X - startX) * travel;
                _mascot.TranslationY = startY + (target.Y - startY) * travel;
                _mascot.Flight = MathF.Sin(MathF.PI * travel) * Math.Sign(target.X - startX) * (t < .5f ? 1 : -1);
            }
            else
            {
                _mascot.TranslationX = fromX + (x - fromX) * t - bias * arc;
                _mascot.TranslationY = Math.Max(0, fromY + (y - fromY) * t - Dp(forward ? 55 : 38) * arc);
                _mascot.Flight = (forward ? 1 : -1) * arc;
            }
            _mascot.Invalidate();
            PositionMascotSpeech();
        };
        animation.AnimationEnd += (_, _) =>
        {
            if (!ReferenceEquals(animation, _mascotFlight)) return;
            _mascotFlight = null;
            _mascot.Flight = 0;
            PositionMascot();
            animation.Dispose();
        };
        animation.Start();
    }

    private void StopMascotFlight()
    {
        _mascotDeparture = null;
        var flight = _mascotFlight;
        _mascotFlight = null;
        flight?.Cancel();
        flight?.Dispose();
        _mascot.Flight = 0;
    }

    private void SayOnScreen(string? message, CancellationToken page)
    {
        if (page.IsCancellationRequested) return;
        var version = ++_speechVersion;
        if (_tab != Tab.Screen || _helperMode == HelperMode.Off || string.IsNullOrWhiteSpace(message))
        {
            _mascotSpeech.Text = "";
            _mascotSpeech.Visibility = ViewStates.Gone;
            return;
        }
        _mascotSpeech.Text = message;
        PositionMascotSpeech();
        _mascotSpeech.PostDelayed(() =>
        {
            if (version == _speechVersion) SayOnScreen(null, page);
        }, 8500);
    }

    private void PositionMascotSpeech()
    {
        if (string.IsNullOrEmpty(_mascotSpeech.Text)) return;
        var visible = !_keyboardOpen && _mascot.Visibility == ViewStates.Visible;
        _mascotSpeech.Visibility = visible ? ViewStates.Visible : ViewStates.Gone;
        if (!visible || _mascotSpeech.Width == 0 || _mascotSpeech.Height == 0) return;
        var gap = Dp(8);
        var center = _mascot.TranslationX + _mascot.Width / 2f;
        var left = Math.Clamp(center - _mascotSpeech.Width / 2f, gap, Math.Max(gap, _mascotHost.Width - _mascotSpeech.Width - gap));
        var height = _mascotSpeech.Height;
        var limit = Math.Max(gap, _mascotHost.Height - height - gap);
        var upper = _mascot.TranslationY + Dp(14) - height;
        var lower = _mascot.TranslationY + Dp(79);
        if (_mascotAvoid is { Width: > 0, Height: > 0 } panel)
        {
            _mascotHost.GetLocationOnScreen(_mascotHostLocation);
            panel.GetLocationOnScreen(_mascotAnchorLocation);
            var panelX = _mascotAnchorLocation[0] - _mascotHostLocation[0];
            if (left < panelX + panel.Width && left + _mascotSpeech.Width > panelX)
            {
                var panelTop = _mascotAnchorLocation[1] - _mascotHostLocation[1];
                var panelBottom = panelTop + panel.Height;
                if (upper < panelBottom && upper + height > panelTop) upper = panelTop - height - gap;
                if (lower < panelBottom && lower + height > panelTop) lower = panelBottom + gap;
            }
        }
        var above = upper >= gap && (lower > limit || _mascot.TranslationY - upper - height <= lower - _mascot.TranslationY - _mascot.Height);
        _mascotSpeech.TranslationX = left;
        _mascotSpeech.TranslationY = Math.Clamp(above ? upper : lower, gap, limit);
        _mascotSpeech.PointAt(center - left, above);
    }
}
