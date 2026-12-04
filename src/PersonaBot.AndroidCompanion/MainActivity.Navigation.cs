using Android.App;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private enum NavigationMode { Buttons, Swipe, Both }

    private static string NavigationLabel(NavigationMode mode) => mode switch
    {
        NavigationMode.Swipe => Loc.Text("Swipe"),
        NavigationMode.Both => Loc.Text("Both"),
        _ => Loc.Text("Buttons")
    };
    private static readonly Tab[] DisplayTabs = [Tab.Chats, Tab.Screen, Tab.Calendar, Tab.Activity];

    private ImageButton NavigationButton(Tab tab, bool selected)
    {
        var label = TabLabel(tab);
        var foreground = selected ? OnAccent : Ink;
        var button = new ImageButton(this)
        {
            ContentDescription = label,
            TooltipText = label,
            Selected = selected,
            ImageTintList = ColorStateList.ValueOf(foreground),
            Background = new RippleDrawable(ColorStateList.ValueOf(Color.Argb(48, foreground.R, foreground.G, foreground.B)),
                Shape(selected ? Accent : Raised, selected ? Accent : Line), null)
        };
        button.SetPadding(0, 0, 0, 0);
        button.SetScaleType(ImageView.ScaleType.Center);
        button.SetImageResource(tab switch
        {
            Tab.Chats => AndroidCompanion.Resource.Drawable.ic_nav_chats,
            Tab.Screen => AndroidCompanion.Resource.Drawable.ic_nav_screen,
            Tab.Calendar => AndroidCompanion.Resource.Drawable.ic_nav_calendar,
            Tab.Activity => AndroidCompanion.Resource.Drawable.ic_nav_activity,
            _ => throw new ArgumentOutOfRangeException(nameof(tab))
        });
        return button;
    }

    private NavigationMode _navigation;
    private Button _screensMenu = null!;
    private bool _keyboardOpen;
    private bool _trackingSwipe;
    private bool _draggingSwipe;
    private bool _settlingSwipe;
    private float _swipeX;
    private float _swipeY;
    private VelocityTracker? _swipeVelocity;
    private Tab? _swipeTarget;
    private LinearLayout? _swipePreview;
    private AndroidHelper.VpsTouchpadView? _swipePreviewScreen;

    private View NavigationSetting()
    {
        var button = ActionButton(NavigationLabel(_navigation));
        button.ContentDescription = Loc.Format("Navigation mode, {0}", NavigationLabel(_navigation));
        button.Click += (_, _) =>
        {
            var modes = Enum.GetValues<NavigationMode>();
            using var dialog = Dialog();
            dialog.SetTitle(Loc.Text("Navigation"));
            dialog.SetSingleChoiceItems(modes.Select(NavigationLabel).ToArray(), Array.IndexOf(modes, _navigation), (sender, item) =>
            {
                _navigation = modes[item.Which];
                _preferences.Edit()!.PutString("navigation", _navigation.ToString())!.Apply();
                (sender as AlertDialog)?.Dismiss();
                Show(Tab.Settings);
            });
            dialog.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
            dialog.Show();
        };
        var hint = _navigation == NavigationMode.Buttons
            ? Loc.Text("Use the buttons below to switch screens.")
            : Loc.Text("Swipe left or right to switch screens. On the VM screen, swipe above the display.");
        return Card(Label(Loc.Text("Navigation"), 16, bold: true), Label(hint, 13, Muted), button);
    }

    private void UpdateNavigationVisibility()
    {
        var buttons = !_keyboardOpen && _navigation != NavigationMode.Swipe ? ViewStates.Visible : ViewStates.Gone;
        var menu = !_keyboardOpen && _navigation == NavigationMode.Swipe ? ViewStates.Visible : ViewStates.Gone;
        if (_nav.Visibility != buttons) _nav.Visibility = buttons;
        if (_screensMenu.Visibility != menu) _screensMenu.Visibility = menu;
    }

    private void ChooseScreen()
    {
        var tabs = DisplayTabs;
        using var dialog = Dialog();
        dialog.SetTitle(Loc.Text("Screens"));
        dialog.SetSingleChoiceItems(tabs.Select(TabLabel).ToArray(), Array.IndexOf(tabs, _tab), (sender, item) =>
        {
            (sender as AlertDialog)?.Dismiss();
            if (tabs[item.Which] != _tab) Show(tabs[item.Which]);
        });
        dialog.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
        dialog.Show();
    }

    public override bool DispatchTouchEvent(MotionEvent? touch)
    {
        if (touch == null) return base.DispatchTouchEvent(touch);
        if (_settlingSwipe) return true;
        switch (touch.ActionMasked)
        {
            case MotionEventActions.Down:
                _swipeX = touch.RawX;
                _swipeY = touch.RawY;
                var width = Window?.DecorView?.Width ?? 0;
                _trackingSwipe = _tab != Tab.Settings && _navigation != NavigationMode.Buttons && !_keyboardOpen
                    && _swipeX > Dp(24) && _swipeX < width - Dp(24)
                    && !_mascot.HitOnScreen(_swipeX, _swipeY)
                    && (_mascotAvoid == null || !ContainsPoint(_mascotAvoid, _swipeX, _swipeY))
                    && (_screen == null || !ContainsPoint(_screen, _swipeX, _swipeY))
                    && (_tab != Tab.Chats || _selected == null || !StartsInScrollableMarkdown(_body, _swipeX, _swipeY));
                _swipeVelocity?.Dispose();
                _swipeVelocity = _trackingSwipe ? VelocityTracker.Obtain() : null;
                _swipeVelocity?.AddMovement(touch);
                break;
            case MotionEventActions.Move when _trackingSwipe:
                _swipeVelocity?.AddMovement(touch);
                var dx = touch.RawX - _swipeX;
                var dy = touch.RawY - _swipeY;
                if (!_draggingSwipe && Math.Abs(dy) > Dp(15) && Math.Abs(dy) > Math.Abs(dx))
                    _trackingSwipe = false;
                if (!_draggingSwipe && Math.Abs(dx) > Dp(14) && Math.Abs(dx) > Math.Abs(dy) * 1.5f)
                {
                    using var cancel = MotionEvent.Obtain(touch)!;
                    cancel.Action = MotionEventActions.Cancel;
                    base.DispatchTouchEvent(cancel);
                    _draggingSwipe = true;
                }
                if (_draggingSwipe)
                {
                    DragPages(dx);
                    return true;
                }
                break;
            case MotionEventActions.PointerDown:
            case MotionEventActions.Cancel:
                _trackingSwipe = false;
                if (_draggingSwipe)
                {
                    SettleSwipe(null);
                    return true;
                }
                break;
            case MotionEventActions.Up when _draggingSwipe:
                _trackingSwipe = false;
                var distance = touch.RawX - _swipeX;
                DragPages(distance);
                _swipeVelocity?.AddMovement(touch);
                _swipeVelocity?.ComputeCurrentVelocity(1000);
                var speed = _swipeVelocity?.XVelocity ?? 0f;
                var fling = Math.Abs(speed) >= Dp(700) && Math.Sign(speed) == Math.Sign(distance) && Math.Abs(distance) >= Dp(32);
                SettleSwipe(fling || Math.Abs(distance) >= _pageHost.Width * .32f ? _swipeTarget : null);
                return true;
            case MotionEventActions.Up:
                _trackingSwipe = false;
                break;
        }
        return base.DispatchTouchEvent(touch);
    }

    private void DragPages(float dx)
    {
        var width = _pageHost.Width;
        if (width == 0) return;
        var next = (int)_tab + (dx <= 0 ? 1 : -1);
        Tab? target = next >= 0 && next < DisplayTabs.Length ? DisplayTabs[next] : null;
        if (target != _swipeTarget)
        {
            RemoveSwipePreview();
            if (target is { } tab) BuildSwipePreview(tab);
        }
        var offset = target == null ? Math.Clamp(dx * .25f, -width * .13f, width * .13f) : Math.Clamp(dx, -width, width);
        _body.TranslationX = offset;
        if (_swipePreview != null) _swipePreview.TranslationX = offset + (target > _tab ? width : -width);
    }

    private void BuildSwipePreview(Tab tab)
    {
        var current = _body;
        var screen = _screen;
        var saveScroll = _saveScroll;
        var preview = CreatePageBody();
        preview.ImportantForAccessibility = ImportantForAccessibility.NoHideDescendants;
        preview.DescendantFocusability = DescendantFocusability.BlockDescendants;
        _body = preview;
        _screen = null;
        try
        {
            RenderPage(tab, new CancellationToken(canceled: true));
            _swipePreviewScreen = _screen;
        }
        finally
        {
            _body = current;
            _screen = screen;
            _saveScroll = saveScroll;
        }
        _swipeTarget = tab;
        _swipePreview = preview;
        preview.TranslationX = tab > _tab ? _pageHost.Width : -_pageHost.Width;
        _pageHost.AddView(preview, new FrameLayout.LayoutParams(-1, -1));
    }

    private void SettleSwipe(Tab? target)
    {
        _draggingSwipe = false;
        _settlingSwipe = true;
        var width = _pageHost.Width;
        var end = target == null ? 0 : target > _tab ? -width : width;
        var neighbourEnd = target != null ? 0 : _swipeTarget > _tab ? width : -width;
        _swipePreview?.Animate()?.TranslationX(neighbourEnd)?.SetDuration(180)?.Start();
        _body.Animate()?.TranslationX(end)?.SetDuration(180)?.WithEndAction(new Java.Lang.Runnable(() =>
        {
            if (!_settlingSwipe) return;
            ResetSwipe();
            if (target is { } tab) Show(tab);
        }))?.Start();
    }

    private void ResetSwipe()
    {
        _settlingSwipe = _draggingSwipe = _trackingSwipe = false;
        _swipeVelocity?.Dispose();
        _swipeVelocity = null;
        _body.Animate()?.Cancel();
        _body.TranslationX = 0;
        RemoveSwipePreview();
    }

    private void RemoveSwipePreview()
    {
        _swipePreviewScreen?.ClearPicture();
        _swipePreviewScreen = null;
        if (_swipePreview != null)
        {
            _swipePreview.Animate()?.Cancel();
            _pageHost.RemoveView(_swipePreview);
        }
        _swipePreview = null;
        _swipeTarget = null;
    }

    private static bool ContainsPoint(View view, float x, float y)
    {
        var origin = new int[2];
        view.GetLocationOnScreen(origin);
        return x >= origin[0] && x < origin[0] + view.Width && y >= origin[1] && y < origin[1] + view.Height;
    }

    private static bool StartsInScrollableMarkdown(View view, float x, float y)
    {
        if (view is not ViewGroup group || view.Visibility != ViewStates.Visible || !ContainsPoint(view, x, y)) return false;
        if (group is MarkdownBlockScroll scroll) return scroll.CanScrollHorizontally(-1) || scroll.CanScrollHorizontally(1);
        for (var i = 0; i < group.ChildCount; i++)
            if (group.GetChildAt(i) is { } child && StartsInScrollableMarkdown(child, x, y)) return true;
        return false;
    }
}
