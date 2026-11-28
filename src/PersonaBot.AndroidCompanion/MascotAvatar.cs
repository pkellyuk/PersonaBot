using System.Numerics;
using System.Runtime.InteropServices;
using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Java.Nio;
using PersonaBot.Mascot;
using SkiaSharp;
using Uptime = Android.OS.SystemClock;

namespace PersonaBot;

internal sealed class MascotAvatar : View
{
    private const int RenderSize = 160;
    private MascotModel _model = new();
    private (MascotOutfit Outfit, uint? Colour) _appearance = (MascotOutfit.Accountant, null);
    private readonly Renderer3D _renderer = new();
    private readonly byte[] _pixels = new byte[RenderSize * RenderSize * 4];
    private readonly Paint _paint = new() { FilterBitmap = true };
    private readonly Rect _target = new();
    private readonly float _touchSlop;
    private readonly int[] _onScreen = new int[2];
    private SKBitmap? _rendered;
    private SKCanvas? _skia;
    private Bitmap? _image;
    private ByteBuffer? _buffer;
    private long _nextFrame;
    private long _started;
    private float _downX, _downY, _lastX, _lastY;
    private bool _pressed, _dragging;
    public bool Helpful { get; set; }
    public float Flight { get; set; }
    public bool Dragging => _dragging;
    public event Action<float, float>? Moved;
    public event Action? MoveFinished;

    public MascotAvatar(Context context) : base(context)
    {
        Clickable = Focusable = true;
        ContentDescription = Loc.Text("PersonaBot helper");
        _touchSlop = ViewConfiguration.Get(context)!.ScaledTouchSlop;
    }

    public void SetPersona(string? avatar, string? colour)
    {
        var appearance = (MascotModel.OutfitFor(avatar ?? (colour == null ? "accountant" : null)), MascotModel.ParseColour(colour));
        if (appearance == _appearance) return;
        _appearance = appearance;
        _model = new(appearance.Item1, appearance.Item2, matchPersonaColour: true);
        _nextFrame = 0;
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (Width == 0 || Height == 0 || !IsShown || WindowVisibility != ViewStates.Visible) return;
        if (_rendered == null)
        {
            _rendered = new SKBitmap(RenderSize, RenderSize, SKColorType.Rgba8888, SKAlphaType.Premul);
            _skia = new SKCanvas(_rendered);
            _image = Bitmap.CreateBitmap(RenderSize, RenderSize, Bitmap.Config.Argb8888!);
            _buffer = ByteBuffer.AllocateDirect(_pixels.Length);
            _started = Uptime.UptimeMillis();
            _nextFrame = 0;
        }
        var now = Uptime.UptimeMillis();
        var motion = ValueAnimator.AreAnimatorsEnabled();
        if (now >= _nextFrame)
        {
            var t = motion ? (now - _started) / 1000f : 0;
            var thrust = Flight != 0 ? 1.5f : Helpful && motion ? .35f : 0;
            var yaw = Flight != 0 ? .16f + Flight * .48f : .15f + MathF.Sin(t * 1.35f) * .13f;
            var lift = Helpful && motion ? MathF.Sin(t * 2.5f) * .10f : 0;
            _model.SetFace(t % 5.7f > 5.5f ? MascotFace.Happy : MascotFace.Open);
            _model.SetThrust(thrust, t);
            _model.Head.Rotation = new(0, -yaw * .36f, MathF.Sin(t * 2) * .04f);
            var world = Matrix4x4.CreateTranslation(0, -1.2f, 0) * Matrix4x4.CreateRotationY(yaw)
                * Matrix4x4.CreateTranslation(0, 1.2f + lift, 0);
            _skia!.Clear(SKColors.Transparent);
            _renderer.Render(_skia, RenderSize, RenderSize, _model.Root, world);
            Marshal.Copy(_rendered.GetPixels(), _pixels, 0, _pixels.Length);
            _buffer!.Rewind();
            _buffer.Put(_pixels);
            _buffer.Rewind();
            _image!.CopyPixelsFromBuffer(_buffer);
            _nextFrame = now + (Flight != 0 ? 50 : 100);
        }
        _target.Set(0, 0, Width, Height);
        if (_image != null) canvas.DrawBitmap(_image, null, _target, _paint);
        if (motion) PostInvalidateDelayed(Math.Max(16, _nextFrame - Uptime.UptimeMillis()));
    }

    public bool HitOnScreen(float rawX, float rawY)
    {
        if (Visibility != ViewStates.Visible) return false;
        GetLocationOnScreen(_onScreen);
        return HitsRobot(rawX - _onScreen[0], rawY - _onScreen[1]);
    }

    private bool HitsRobot(float x, float y)
    {
        return _image is { } image && Width > 0 && Height > 0 && x >= 0 && x < Width && y >= 0 && y < Height &&
            (uint)image.GetPixel((int)(x * RenderSize / Width), (int)(y * RenderSize / Height)) >> 24 > 45;
    }

    public override bool OnTouchEvent(MotionEvent? touch)
    {
        if (touch == null) return false;
        switch (touch.ActionMasked)
        {
            case MotionEventActions.Down:
                if (!HitsRobot(touch.GetX(), touch.GetY())) return false;
                _pressed = true;
                _dragging = false;
                _downX = _lastX = touch.RawX;
                _downY = _lastY = touch.RawY;
                return true;
            case MotionEventActions.Move when _pressed:
                if (!_dragging && (Math.Abs(touch.RawX - _downX) > _touchSlop || Math.Abs(touch.RawY - _downY) > _touchSlop))
                    _dragging = true;
                if (_dragging) Moved?.Invoke(touch.RawX - _lastX, touch.RawY - _lastY);
                _lastX = touch.RawX;
                _lastY = touch.RawY;
                return true;
            case MotionEventActions.Up when _pressed:
            case MotionEventActions.Cancel when _pressed:
                var wasDragging = _dragging;
                _pressed = _dragging = false;
                if (wasDragging) MoveFinished?.Invoke();
                else if (touch.ActionMasked == MotionEventActions.Up) PerformClick();
                return true;
            default:
                return _pressed;
        }
    }

    public override bool PerformClick() => base.PerformClick();

    protected override void OnWindowVisibilityChanged(ViewStates visibility)
    {
        base.OnWindowVisibilityChanged(visibility);
        if (visibility == ViewStates.Visible) Invalidate();
    }

    protected override void OnDetachedFromWindow()
    {
        _skia?.Dispose();
        _skia = null;
        _rendered?.Dispose();
        _rendered = null;
        _buffer?.Dispose();
        _buffer = null;
        _image?.Dispose();
        _image = null;
        base.OnDetachedFromWindow();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _paint.Dispose(); _target.Dispose(); }
        base.Dispose(disposing);
    }
}
