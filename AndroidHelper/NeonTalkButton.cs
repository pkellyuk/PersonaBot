using System;
using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Runtime;
using Android.Util;
using Android.Views;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// The round press-and-hold button, drawn rather than themed.
///
/// A stock <c>Button</c> cannot do this: the halo is a blurred stroke, the rim is a
/// sweep gradient, and the level ring has to follow the microphone in real time. All
/// three are one <see cref="OnDraw"/>, which is cheaper than stacking four views and
/// animating them against each other.
///
/// The view only draws. Whether a press starts a recording is the activity's business,
/// and it decides that from the touch events this view lets through untouched.
/// </summary>
public sealed class NeonTalkButton : View
{
    /// <summary>
    /// Diameter the button asks for when the parent will let it choose. It asks rather
    /// than insists: when the soft keyboard is up there may be less room than this, and
    /// a button that refuses to shrink is one that gets cut off by the screen edge.
    /// </summary>
    private const float PreferredDiameterDip = 132f;

    /// <summary>How far outside the rim the halo reaches.</summary>
    private const float HaloDip = 18f;

    private readonly Paint _haloPaint;
    private readonly Paint _rimPaint;
    private readonly Paint _fillPaint;
    private readonly Paint _ringPaint;
    private readonly Paint _textPaint;
    private readonly Paint _subTextPaint;

    private ValueAnimator? _pulseAnimator;

    /// <summary>0..1, drives the breathing halo while armed.</summary>
    private float _pulse;

    /// <summary>0..1, the expanding ring that follows a press.</summary>
    private float _ripple;

    private bool _recording;
    private string _caption = "HOLD";
    private string _subCaption = "TO TALK";

    public NeonTalkButton(Context context) : base(context)
    {
        AutomatonDebug.LogInfo("NeonTalkButton: Constructor entry");

        if (context == null)
        {
            AutomatonDebug.LogError("NeonTalkButton: context is null");
            throw new ArgumentNullException(nameof(context));
        }

        // BlurMaskFilter is not supported by the hardware pipeline, and the halo is the
        // whole look, so this one view renders in software.
        SetLayerType(LayerType.Software, null);

        _haloPaint = new Paint(PaintFlags.AntiAlias);
        _haloPaint.SetStyle(Paint.Style.Stroke);

        _rimPaint = new Paint(PaintFlags.AntiAlias);
        _rimPaint.SetStyle(Paint.Style.Stroke);

        _fillPaint = new Paint(PaintFlags.AntiAlias);
        _fillPaint.SetStyle(Paint.Style.Fill);

        _ringPaint = new Paint(PaintFlags.AntiAlias);
        _ringPaint.SetStyle(Paint.Style.Stroke);

        _textPaint = new Paint(PaintFlags.AntiAlias)
        {
            TextAlign = Paint.Align.Center
        };
        _textPaint.SetTypeface(NeonTheme.MonoBold);

        _subTextPaint = new Paint(PaintFlags.AntiAlias)
        {
            TextAlign = Paint.Align.Center
        };
        _subTextPaint.SetTypeface(NeonTheme.MonoBold);

        Clickable = true;
        Focusable = true;

        AutomatonDebug.LogInfo("NeonTalkButton: Constructor exit");
    }

    /// <summary>Required by the runtime when Android inflates or restores the view.</summary>
    protected NeonTalkButton(IntPtr handle, JniHandleOwnership transfer) : base(handle, transfer)
    {
    }

    /// <summary>
    /// Switches between the two states the button has. Recording lights the rim cyan and
    /// starts the halo breathing; idle settles it back to a steady magenta.
    /// </summary>
    public bool Recording
    {
        get => _recording;
        set
        {
            if (_recording == value)
            {
                return;
            }

            AutomatonDebug.LogInfo($"NeonTalkButton.Recording: {_recording} -> {value}");
            _recording = value;
            _caption = value ? "REC" : "HOLD";
            _subCaption = value ? "RELEASE" : "TO TALK";

            if (value)
            {
                StartPulse();
            }
            else
            {
                StopPulse();
            }

            Invalidate();
        }
    }

    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        var preferred = NeonTheme.Dip(Context!, PreferredDiameterDip);

        var width = ResolveSize(preferred, widthMeasureSpec);
        var height = ResolveSize(preferred, heightMeasureSpec);

        // Square, always: an oval button with a circular halo looks like a mistake.
        var side = Math.Min(width, height);
        SetMeasuredDimension(side, side);
    }

    protected override void OnDraw(Canvas? canvas)
    {
        if (canvas == null)
        {
            return;
        }

        var cx = Width / 2f;
        var cy = Height / 2f;

        var halo = NeonTheme.Dip(Context!, HaloDip);
        var rimWidth = NeonTheme.Dip(Context!, 3f);
        var radius = Math.Min(cx, cy) - halo - rimWidth;

        if (radius <= 0)
        {
            return;
        }

        var accent = _recording ? NeonTheme.Cyan : NeonTheme.Magenta;
        var counter = _recording ? NeonTheme.Magenta : NeonTheme.Violet;
        var breathe = _recording ? _pulse : 0.35f;

        DrawHalo(canvas, cx, cy, radius, halo, accent, breathe);
        DrawFace(canvas, cx, cy, radius, accent, counter);
        DrawRipple(canvas, cx, cy, radius, halo, accent);
        DrawRim(canvas, cx, cy, radius, rimWidth, accent, counter);
        DrawCaption(canvas, cx, cy, radius, accent);
    }

    /// <summary>The blurred ring outside the rim. This is what makes it read as lit.</summary>
    private void DrawHalo(Canvas canvas, float cx, float cy, float radius, float halo, Color accent, float breathe)
    {
        var strength = 0.45f + 0.55f * breathe;

        _haloPaint.Color = NeonTheme.WithAlpha(accent, (int)(150 * strength));
        _haloPaint.StrokeWidth = halo * 0.9f;
        _haloPaint.SetMaskFilter(new BlurMaskFilter(halo, BlurMaskFilter.Blur.Normal));
        canvas.DrawCircle(cx, cy, radius + halo * 0.4f, _haloPaint);
        _haloPaint.SetMaskFilter(null);
    }

    /// <summary>The dish inside the rim: a radial gradient so the centre sits back.</summary>
    private void DrawFace(Canvas canvas, float cx, float cy, float radius, Color accent, Color counter)
    {
        var shader = new RadialGradient(
            cx,
            cy - radius * 0.25f,
            radius * 1.35f,
            [
                NeonTheme.WithAlpha(NeonTheme.Mix(accent, NeonTheme.PanelHigh, 0.72f), 255).ToArgb(),
                NeonTheme.WithAlpha(NeonTheme.Mix(counter, NeonTheme.Void, 0.80f), 255).ToArgb(),
                NeonTheme.Void.ToArgb()
            ],
            [0f, 0.62f, 1f],
            Shader.TileMode.Clamp);

        _fillPaint.SetShader(shader);
        canvas.DrawCircle(cx, cy, radius, _fillPaint);
        _fillPaint.SetShader(null);
    }

    /// <summary>
    /// The ring that runs outward from a press. It is the only feedback that the touch
    /// registered before the first word is spoken.
    /// </summary>
    private void DrawRipple(Canvas canvas, float cx, float cy, float radius, float halo, Color accent)
    {
        if (_ripple <= 0f || _ripple >= 1f)
        {
            return;
        }

        _ringPaint.Color = NeonTheme.WithAlpha(accent, (int)(180 * (1f - _ripple)));
        _ringPaint.StrokeWidth = NeonTheme.Dip(Context!, 2f);
        _ringPaint.SetMaskFilter(null);
        canvas.DrawCircle(cx, cy, radius * 0.35f + (radius + halo) * 0.65f * _ripple, _ringPaint);
    }

    /// <summary>The hard edge, swept between the two accents so it is not a flat circle.</summary>
    private void DrawRim(Canvas canvas, float cx, float cy, float radius, float rimWidth, Color accent, Color counter)
    {
        var shader = new SweepGradient(
            cx,
            cy,
            [
                accent.ToArgb(),
                counter.ToArgb(),
                accent.ToArgb(),
                counter.ToArgb(),
                accent.ToArgb()
            ],
            [0f, 0.25f, 0.5f, 0.75f, 1f]);

        _rimPaint.SetShader(shader);
        _rimPaint.StrokeWidth = rimWidth;
        canvas.DrawCircle(cx, cy, radius, _rimPaint);
        _rimPaint.SetShader(null);
    }

    private void DrawCaption(Canvas canvas, float cx, float cy, float radius, Color accent)
    {
        _textPaint.Color = NeonTheme.Ink;
        _textPaint.TextSize = radius * 0.34f;
        _textPaint.SetShadowLayer(radius * 0.14f, 0f, 0f, NeonTheme.WithAlpha(accent, 220));
        canvas.DrawText(_caption, cx, cy + radius * 0.06f, _textPaint);
        _textPaint.ClearShadowLayer();

        _subTextPaint.Color = NeonTheme.WithAlpha(NeonTheme.Ink, 170);
        _subTextPaint.TextSize = radius * 0.13f;
        _subTextPaint.LetterSpacing = 0.24f;
        canvas.DrawText(_subCaption, cx, cy + radius * 0.30f, _subTextPaint);
    }

    /// <summary>
    /// Runs the press ring outward once. Called by the activity when a press is accepted,
    /// not on every touch: a ripple on a press that was refused says the wrong thing.
    /// </summary>
    public void Ripple()
    {
        AutomatonDebug.Log("NeonTalkButton.Ripple: Entry");

        var animator = ValueAnimator.OfFloat(0f, 1f);
        animator.SetDuration(520);
        animator.Update += (_, e) =>
        {
            _ripple = e.Animation?.AnimatedValue is Java.Lang.Float value ? value.FloatValue() : 1f;
            Invalidate();
        };
        animator.Start();

        AutomatonDebug.Log("NeonTalkButton.Ripple: Exit");
    }

    private void StartPulse()
    {
        AutomatonDebug.Log("NeonTalkButton.StartPulse: Entry");

        StopPulse();

        var animator = ValueAnimator.OfFloat(0.25f, 1f);
        animator.SetDuration(760);
        animator.RepeatMode = ValueAnimatorRepeatMode.Reverse;
        animator.RepeatCount = ValueAnimator.Infinite;
        animator.Update += (_, e) =>
        {
            _pulse = e.Animation?.AnimatedValue is Java.Lang.Float value ? value.FloatValue() : 0.5f;
            Invalidate();
        };
        animator.Start();

        _pulseAnimator = animator;
        AutomatonDebug.Log("NeonTalkButton.StartPulse: Exit");
    }

    private void StopPulse()
    {
        var animator = _pulseAnimator;
        _pulseAnimator = null;

        if (animator == null)
        {
            return;
        }

        animator.Cancel();
        animator.Dispose();
        _pulse = 0f;
    }

    protected override void OnDetachedFromWindow()
    {
        AutomatonDebug.LogInfo("NeonTalkButton.OnDetachedFromWindow: Entry");

        // An animator holding a detached view keeps invalidating something nobody can
        // see, and keeps the activity alive with it.
        StopPulse();
        base.OnDetachedFromWindow();

        AutomatonDebug.LogInfo("NeonTalkButton.OnDetachedFromWindow: Exit");
    }
}
