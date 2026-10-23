using System;
using System.Collections.Generic;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>The app's screens, in the row they sit in: swiping moves along it.</summary>
public enum DirectorPage
{
    Settings = 0,
    Inbox = 1,
    Chat = 2,
    Vps = 3
}

/// <summary>
/// Swiping between the app's screens: Settings | Inbox | Chat | VPS, the Chat screen first. Pulling
/// a screen leftwards (the finger moving right to left) brings in the one to its right; rightwards,
/// the one to its left.
///
/// The screens read as one long strip: while dragged, the screen follows the finger exactly and its
/// neighbour slides in beside it - a picture of that screen as it was last seen (each screen is
/// photographed as it is left), or its name on the page background before it has ever been open.
/// Once the screen is 60% of the way off, the strip finishes the slide by itself and the real
/// neighbour takes the picture's place with no second animation. Let go before then and it springs
/// back, unless it was flung.
///
/// Because the Chat screen is where the app starts (<see cref="PageNavigator.Home"/>), moving away
/// from it opens a screen on top and moving back towards it closes that one; Back is "one screen
/// towards the Chat screen".
///
/// Fed from the activity's DispatchTouchEvent, so it sees every touch before any view does. A swipe
/// is claimed only once it is plainly sideways; until then taps, buttons and scrolling work as
/// ever, and once claimed the views underneath are sent a cancel. Optionally, a pull down on part
/// of the screen (the Chat screen's header) opens something over it.
/// </summary>
public sealed class PageNavigator
{
    /// <summary>How far off the screen must be dragged before the screen changes.</summary>
    private const float CommitShare = 0.60f;

    /// <summary>A fling changes screen once it has covered this much, short of <see cref="CommitShare"/>.</summary>
    private const float FlingShare = 0.30f;

    /// <summary>How far the page follows a pull down, as a share of the pull.</summary>
    private const float PullFollowShare = 0.35f;

    /// <summary>Past the last screen the page gives a little, then stops.</summary>
    private const float EdgeGive = 0.15f;

    /// <summary>How long the strip takes to finish a slide or spring back, at most.</summary>
    private const int SettleMs = 160;

    /// <summary>Where the app starts, and where Back leads.</summary>
    public const DirectorPage Home = DirectorPage.Chat;

    private static readonly string[] Names = { "Settings", "Inbox", "Chat", "VPS" };

    // The last picture of each screen, for its neighbours to show while swiping. One per screen.
    private static readonly Dictionary<DirectorPage, Bitmap> Snapshots = new();
    private static readonly object SnapshotLock = new();

    private readonly Activity _activity;
    private readonly DirectorPage _page;
    private readonly Func<MotionEvent, bool>? _blocksSwipeAt;
    private readonly Func<MotionEvent, bool>? _pullDownAt;
    private readonly Action? _pulledDown;
    private readonly int _slop;
    private readonly int _flingVelocity;

    private VelocityTracker? _velocity;
    private float _downX;
    private float _downY;
    private bool _tracking;
    private bool _pullTracking;
    private bool _claimed;
    private bool _claimedPull;

    // The screen is changing (the strip is finishing its slide); touches until the next Down are ignored.
    private bool _settling;

    // The neighbour sliding in beside this screen, and which screen it is.
    private FrameLayout? _neighbourView;
    private DirectorPage? _neighbourPage;

    /// <param name="activity">The screen.</param>
    /// <param name="page">Where it sits in the row.</param>
    /// <param name="blocksSwipeAt">True where a touch must not start a swipe (a touchpad in use).</param>
    /// <param name="pullDownAt">True where a pull down opens <paramref name="pulledDown"/>.</param>
    /// <param name="pulledDown">What a pull down opens.</param>
    public PageNavigator(
        Activity activity,
        DirectorPage page,
        Func<MotionEvent, bool>? blocksSwipeAt = null,
        Func<MotionEvent, bool>? pullDownAt = null,
        Action? pulledDown = null)
    {
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _page = page;
        _blocksSwipeAt = blocksSwipeAt;
        _pullDownAt = pullDownAt;
        _pulledDown = pulledDown;
        var config = ViewConfiguration.Get(activity);
        _slop = (config?.ScaledTouchSlop ?? 16) * 2;
        _flingVelocity = Math.Max(800, (config?.ScaledMinimumFlingVelocity ?? 100) * 6);

        // The Chat screen is the bottom of the app: its Back leaves the app, as the system does it.
        if (page != Home)
        {
            HandleBack(activity, () => Back());
        }
    }

    /// <summary>
    /// Routes Back - the key, and the edge swipe - to <paramref name="onBack"/>. From Android 16
    /// (this app targets it) the system handles Back itself unless a callback is registered, never
    /// calling OnBackPressed: it closed the screen with its own slide to the right, so Settings
    /// vanished the wrong way. Below Android 13 OnBackPressed still comes, and the screens call
    /// <see cref="Back"/> from there.
    /// </summary>
    public static void HandleBack(Activity activity, Action onBack)
    {
        if (activity == null || onBack == null || !OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            return;
        }

        activity.OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(0, new BackCallback(onBack));
        AutomatonDebug.LogInfo($"PageNavigator.HandleBack: Back on {activity.GetType().Name} is handled here");
    }

    private sealed class BackCallback(Action onBack) : Java.Lang.Object, Android.Window.IOnBackInvokedCallback
    {
        public void OnBackInvoked()
        {
            AutomatonDebug.LogInfo("PageNavigator.BackCallback: Back");
            onBack();
        }
    }

    /// <summary>
    /// A slim line saying where this screen is in the row - "Settings · Inbox · Chat · VPS" with
    /// this one lit - so the swipes can be found without buttons.
    /// </summary>
    public static TextView Indicator(Context context, DirectorPage page)
    {
        var text = new Android.Text.SpannableStringBuilder();
        for (var i = 0; i < Names.Length; i++)
        {
            if (i > 0)
            {
                text.Append("  ·  ");
            }

            var start = text.Length();
            text.Append(Names[i]);
            var colour = i == (int)page ? NeonTheme.Magenta : NeonTheme.Dim;
            text.SetSpan(new Android.Text.Style.ForegroundColorSpan(colour), start, text.Length(), Android.Text.SpanTypes.ExclusiveExclusive);
        }

        var view = new TextView(context) { TextSize = 11f, Gravity = GravityFlags.Center };
        view.SetText(text, TextView.BufferType.Spannable);
        view.SetPadding(0, 0, 0, NeonTheme.Dip(context, 6));
        return view;
    }

    /// <summary>Puts the page back where it belongs; called as the screen comes back to the front.</summary>
    public void Reset()
    {
        var page = PageRoot();
        if (page != null)
        {
            page.Animate()?.Cancel();
            page.TranslationX = 0f;
            page.TranslationY = 0f;
        }

        RemoveNeighbour();
        _tracking = false;
        _pullTracking = false;
        _claimed = false;
        _claimedPull = false;
        _settling = false;
    }

    /// <summary>
    /// Photographs this screen for its neighbours to show while they are swiped. Called as the
    /// screen is left (OnPause) and as a swipe on it begins.
    /// </summary>
    public void Snapshot()
    {
        var page = PageRoot();
        if (page == null || page.Width <= 0 || page.Height <= 0)
        {
            return;
        }

        try
        {
            // RGB 565: half the memory of a full-colour picture, and only seen while moving.
            var bitmap = Bitmap.CreateBitmap(page.Width, page.Height, Bitmap.Config.Rgb565!);
            using (var canvas = new Canvas(bitmap))
            {
                // Draw ignores the view's own translation, so a screen mid-slide photographs whole.
                page.Draw(canvas);
            }

            // The old picture is left to the collector, not recycled: another screen's strip may
            // still be holding it.
            lock (SnapshotLock)
            {
                Snapshots[_page] = bitmap;
            }
        }
        catch (Exception ex)
        {
            // A missing picture costs only the look of the next swipe.
            AutomatonDebug.LogWarning($"PageNavigator.Snapshot: {_page} could not be photographed: {ex.Message}");
        }
    }

    /// <summary>
    /// Call from DispatchTouchEvent with the activity's own base.DispatchTouchEvent. Returns what
    /// DispatchTouchEvent should return.
    /// </summary>
    public bool Dispatch(MotionEvent? e, Func<MotionEvent?, bool> baseDispatch)
    {
        if (e == null)
        {
            return baseDispatch(e);
        }

        // Mid-slide the screen is already changing; nothing underneath gets this touch.
        if (_settling && e.ActionMasked != MotionEventActions.Down)
        {
            return true;
        }

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                if (_settling)
                {
                    return true;
                }

                _downX = e.RawX;
                _downY = e.RawY;
                _claimed = false;
                _claimedPull = false;
                _tracking = _blocksSwipeAt?.Invoke(e) != true;
                _pullTracking = _pullDownAt?.Invoke(e) == true;
                _velocity?.Recycle();
                _velocity = VelocityTracker.Obtain();
                _velocity?.AddMovement(e);
                return baseDispatch(e);

            case MotionEventActions.PointerDown:
                // Two fingers are a pinch or a scroll, never a swipe between screens.
                if (!_claimed && !_claimedPull)
                {
                    _tracking = false;
                    _pullTracking = false;
                }

                return _claimed || _claimedPull || baseDispatch(e);

            case MotionEventActions.Move:
                _velocity?.AddMovement(e);
                if (_claimed)
                {
                    Drag(e.RawX - _downX);
                    return true;
                }

                if (_claimedPull)
                {
                    FollowDown(e.RawY - _downY);
                    return true;
                }

                if (TryClaim(e))
                {
                    CancelChildren(e, baseDispatch);
                    return true;
                }

                return baseDispatch(e);

            case MotionEventActions.Up:
                _velocity?.AddMovement(e);
                if (_claimed)
                {
                    Release(e.RawX - _downX);
                    return true;
                }

                if (_claimedPull)
                {
                    ReleasePull(e.RawY - _downY);
                    return true;
                }

                return baseDispatch(e);

            case MotionEventActions.Cancel:
                if (_claimed || _claimedPull)
                {
                    _claimed = false;
                    _claimedPull = false;
                    SpringBack();
                    return true;
                }

                return baseDispatch(e);

            default:
                return _claimed || _claimedPull || baseDispatch(e);
        }
    }

    /// <summary>
    /// Opens the screen on the given side with a plain slide - for Back, Save on Settings and the
    /// like, where nothing was dragged.
    /// </summary>
    public void Go(DirectorPage target)
    {
        AutomatonDebug.LogInfo($"PageNavigator.Go: {_page} -> {target}");
        if (target == _page)
        {
            return;
        }

        Snapshot();
        Reset();
        Navigate(target);
        Slide(target > _page);
    }

    /// <summary>Back: one screen towards the Chat screen. False on the Chat screen itself (leave the app).</summary>
    public bool Back()
    {
        if (_page == Home)
        {
            return false;
        }

        Go(_page > Home ? _page - 1 : _page + 1);
        return true;
    }

    private bool TryClaim(MotionEvent e)
    {
        var dx = e.RawX - _downX;
        var dy = e.RawY - _downY;

        if (_tracking && Math.Abs(dx) > _slop && Math.Abs(dx) > Math.Abs(dy) * 2f)
        {
            AutomatonDebug.Log($"PageNavigator.TryClaim: a sideways swipe on {_page} (dx={dx:0}, dy={dy:0})");
            _claimed = true;
            Snapshot();
            return true;
        }

        if (_pullTracking && dy > _slop && dy > Math.Abs(dx) * 2f)
        {
            AutomatonDebug.Log($"PageNavigator.TryClaim: a pull down on {_page} (dy={dy:0})");
            _claimedPull = true;
            return true;
        }

        return false;
    }

    /// <summary>The screen a drag of <paramref name="dx"/> leads to, if there is one.</summary>
    private DirectorPage? Neighbour(float dx)
    {
        // Finger right to left (dx below zero) brings in the screen to the right.
        var target = (int)_page + (dx < 0 ? 1 : -1);
        return target < (int)DirectorPage.Settings || target > (int)DirectorPage.Vps ? null : (DirectorPage)target;
    }

    /// <summary>Moves the strip with the finger, and changes screen once it is far enough off.</summary>
    private void Drag(float dx)
    {
        var page = PageRoot();
        if (page == null)
        {
            return;
        }

        var width = Width();
        var target = Neighbour(dx);
        if (target == null)
        {
            // The end of the row: the page gives a little and goes no further.
            RemoveNeighbour();
            page.TranslationX = Math.Clamp(dx * 0.3f, -width * EdgeGive, width * EdgeGive);
            return;
        }

        ShowNeighbour(target.Value);
        page.TranslationX = dx;
        if (_neighbourView != null)
        {
            _neighbourView.TranslationX = dx < 0 ? dx + width : dx - width;
        }

        if (Math.Abs(dx) >= width * CommitShare)
        {
            AutomatonDebug.LogInfo($"PageNavigator.Drag: {_page} -> {target} at {Math.Abs(dx) / width:P0} off (dx={dx:0})");
            _claimed = false;
            Settle(target.Value, dx < 0);
        }
    }

    private void Release(float dx)
    {
        _claimed = false;
        _velocity?.ComputeCurrentVelocity(1000);
        var speed = _velocity?.XVelocity ?? 0f;
        var width = Width();
        var target = Neighbour(dx);
        var flung = Math.Abs(speed) > _flingVelocity && Math.Sign(speed) == Math.Sign(dx) && Math.Abs(dx) > width * FlingShare;

        if (flung && target != null)
        {
            AutomatonDebug.LogInfo($"PageNavigator.Release: flung {_page} -> {target} (dx={dx:0}, speed={speed:0})");
            Settle(target.Value, dx < 0);
            return;
        }

        AutomatonDebug.Log($"PageNavigator.Release: not far enough (dx={dx:0}, speed={speed:0}); springing back");
        SpringBack();
    }

    /// <summary>Finishes the slide by itself, then hands over to the real screen with no second animation.</summary>
    private void Settle(DirectorPage target, bool towardsRight)
    {
        var page = PageRoot();
        if (page == null)
        {
            Navigate(target);
            Slide(towardsRight);
            return;
        }

        _settling = true;
        var width = Width();
        var end = towardsRight ? -width : width;
        var remaining = Math.Abs(end - page.TranslationX) / width;
        var duration = (long)Math.Max(60, SettleMs * remaining);

        _neighbourView?.Animate()?.TranslationX(0f)?.SetDuration(duration)?.Start();
        page.Animate()?
            .TranslationX(end)?
            .SetDuration(duration)?
            .WithEndAction(new Java.Lang.Runnable(() =>
            {
                Navigate(target);
#pragma warning disable CA1422 // OverridePendingTransition still works; its replacement is not for this
                _activity.OverridePendingTransition(0, 0);
#pragma warning restore CA1422
            }))?
            .Start();
    }

    private void SpringBack()
    {
        var page = PageRoot();
        if (page == null)
        {
            RemoveNeighbour();
            return;
        }

        var width = Width();
        var neighbour = _neighbourView;
        if (neighbour != null)
        {
            var away = page.TranslationX < 0 ? width : -width;
            neighbour.Animate()?.TranslationX(away)?.SetDuration(SettleMs)?.Start();
        }

        page.Animate()?
            .TranslationX(0f)?
            .TranslationY(0f)?
            .SetDuration(SettleMs)?
            .WithEndAction(new Java.Lang.Runnable(RemoveNeighbour))?
            .Start();
    }

    private void FollowDown(float dy)
    {
        var page = PageRoot();
        if (page != null)
        {
            page.TranslationY = Math.Max(0f, dy) * PullFollowShare;
        }
    }

    private void ReleasePull(float dy)
    {
        _claimedPull = false;
        _velocity?.ComputeCurrentVelocity(1000);
        var speed = _velocity?.YVelocity ?? 0f;
        var height = _activity.Window?.DecorView?.Height ?? 2000;
        if (dy > height * 0.12f || (speed > _flingVelocity && dy > 0))
        {
            AutomatonDebug.LogInfo($"PageNavigator.ReleasePull: pulled down on {_page} (dy={dy:0}, speed={speed:0})");
            Reset();
            _pulledDown?.Invoke();
            return;
        }

        SpringBack();
    }

    /// <summary>Puts the neighbour beside the page: its last picture, or its name before it has one.</summary>
    private void ShowNeighbour(DirectorPage target)
    {
        if (_neighbourView != null && _neighbourPage == target)
        {
            return;
        }

        RemoveNeighbour();
        var content = Content();
        if (content == null)
        {
            return;
        }

        var holder = new FrameLayout(_activity)
        {
            LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
            Background = NeonTheme.PageBackground()
        };

        Bitmap? picture;
        lock (SnapshotLock)
        {
            Snapshots.TryGetValue(target, out picture);
        }

        if (picture != null && !picture.IsRecycled)
        {
            var image = new ImageView(_activity)
            {
                LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent)
            };
            image.SetScaleType(ImageView.ScaleType.FitXy);
            image.SetImageBitmap(picture);
            holder.AddView(image);
        }
        else
        {
            // Never open yet: its name, on the edge that comes into view first.
            var name = NeonTheme.Heading(_activity, Names[(int)target], NeonTheme.Magenta, 22f);
            name.Gravity = (target > _page ? GravityFlags.Start : GravityFlags.End) | GravityFlags.CenterVertical;
            var edge = NeonTheme.Dip(_activity, 24);
            name.SetPadding(edge, 0, edge, 0);
            name.LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
            holder.AddView(name);
        }

        holder.TranslationX = target > _page ? Width() : -Width();
        content.AddView(holder);
        _neighbourView = holder;
        _neighbourPage = target;
    }

    private void RemoveNeighbour()
    {
        if (_neighbourView == null)
        {
            return;
        }

        _neighbourView.Animate()?.Cancel();
        (_neighbourView.Parent as ViewGroup)?.RemoveView(_neighbourView);
        _neighbourView = null;
        _neighbourPage = null;
    }

    /// <summary>Opens a screen further from the Chat screen, or closes this one towards it.</summary>
    private void Navigate(DirectorPage target)
    {
        var awayFromHome = Math.Abs((int)target - (int)Home) > Math.Abs((int)_page - (int)Home);
        if (awayFromHome)
        {
            _activity.StartActivity(new Intent(_activity, ActivityFor(target)));
        }
        else
        {
            _activity.Finish();
        }
    }

    private void CancelChildren(MotionEvent e, Func<MotionEvent?, bool> baseDispatch)
    {
        // The views underneath saw the touch begin; they are told it ended, so a held button lets
        // go and a list stops scrolling.
        var cancel = MotionEvent.Obtain(e);
        if (cancel == null)
        {
            return;
        }

        cancel.Action = MotionEventActions.Cancel;
        baseDispatch(cancel);
        cancel.Recycle();
    }

    private FrameLayout? Content() => _activity.FindViewById<FrameLayout>(Android.Resource.Id.Content);

    /// <summary>The screen's own layout: the first child of the window's content frame.</summary>
    private View? PageRoot()
    {
        var content = Content();
        return content != null && content.ChildCount > 0 ? content.GetChildAt(0) : null;
    }

    private float Width() => Math.Max(1, Content()?.Width ?? _activity.Window?.DecorView?.Width ?? 1080);

    private void Slide(bool towardsRight)
    {
        // The new screen comes from the side the finger would have pulled it in from.
#pragma warning disable CA1422 // OverridePendingTransition still works; its replacement is not for this
        if (towardsRight)
        {
            _activity.OverridePendingTransition(Resource.Animation.slide_in_right, Resource.Animation.slide_out_left);
        }
        else
        {
            _activity.OverridePendingTransition(Android.Resource.Animation.SlideInLeft, Android.Resource.Animation.SlideOutRight);
        }
#pragma warning restore CA1422
    }

    private static Type ActivityFor(DirectorPage page) => page switch
    {
        DirectorPage.Settings => typeof(SettingsActivity),
        DirectorPage.Inbox => typeof(InboxActivity),
        DirectorPage.Vps => typeof(ComputerActivity),
        _ => typeof(ChatActivity)
    };

    /// <summary>True when the touch is inside <paramref name="view"/> on screen.</summary>
    public static bool IsInside(View? view, MotionEvent e)
    {
        if (view == null || view.Visibility != ViewStates.Visible)
        {
            return false;
        }

        var at = new int[2];
        view.GetLocationOnScreen(at);
        return e.RawX >= at[0] && e.RawX < at[0] + view.Width && e.RawY >= at[1] && e.RawY < at[1] + view.Height;
    }

    /// <summary>True when the touch is above <paramref name="view"/>'s top on screen.</summary>
    public static bool IsAbove(View? view, MotionEvent e)
    {
        if (view == null)
        {
            return false;
        }

        var at = new int[2];
        view.GetLocationOnScreen(at);
        return e.RawY < at[1];
    }
}
