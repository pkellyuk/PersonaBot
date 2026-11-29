using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

namespace PersonaBot;

internal sealed class RecordingImageView : ImageView
{
    private readonly Matrix _transform = new();
    private readonly PinchListener _pinch;
    private readonly ScaleGestureDetector _gestures;
    private float _zoom = 1;
    private float _panX, _panY, _lastX, _lastY;
    private bool _dragging;

    public RecordingImageView(Context context) : base(context)
    {
        SetScaleType(ScaleType.Matrix);
        _pinch = new PinchListener(this);
        _gestures = new ScaleGestureDetector(context, _pinch);
    }

    public void ShowFrame(Bitmap? frame)
    {
        SetImageBitmap(frame);
        ApplyTransform();
    }

    protected override void OnSizeChanged(int width, int height, int oldWidth, int oldHeight)
    {
        base.OnSizeChanged(width, height, oldWidth, oldHeight);
        ApplyTransform();
    }

    public override bool OnTouchEvent(MotionEvent? touch)
    {
        if (touch == null || Drawable == null) return false;
        _gestures.OnTouchEvent(touch);
        if (_gestures.IsInProgress || touch.PointerCount != 1)
        {
            _dragging = false;
            return true;
        }
        if (touch.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel)
        {
            _dragging = false;
            return true;
        }

        var x = touch.GetX();
        var y = touch.GetY();
        if (_dragging && touch.ActionMasked == MotionEventActions.Move)
        {
            _panX += x - _lastX;
            _panY += y - _lastY;
            ApplyTransform();
        }
        _lastX = x;
        _lastY = y;
        _dragging = true;
        return true;
    }

    private void Pinch(float factor, float x, float y, float previousX, float previousY)
    {
        if (!float.IsFinite(factor) || factor <= 0) return;
        var zoom = Math.Clamp(_zoom * factor, 1, 6);
        var ratio = zoom / _zoom;
        var centerX = Width / 2f;
        var centerY = Height / 2f;
        _panX = x - centerX + (_panX - (previousX - centerX)) * ratio;
        _panY = y - centerY + (_panY - (previousY - centerY)) * ratio;
        _zoom = zoom;
        ApplyTransform();
    }

    private void ApplyTransform()
    {
        if (Drawable is not { IntrinsicWidth: > 0, IntrinsicHeight: > 0 } drawable || Width <= 0 || Height <= 0) return;
        var scale = Math.Min((float)Width / drawable.IntrinsicWidth, (float)Height / drawable.IntrinsicHeight) * _zoom;
        var x = (Width - drawable.IntrinsicWidth * scale) / 2f;
        var y = (Height - drawable.IntrinsicHeight * scale) / 2f;
        var maxX = Math.Max(0, -x);
        var maxY = Math.Max(0, -y);
        _panX = Math.Clamp(_panX, -maxX, maxX);
        _panY = Math.Clamp(_panY, -maxY, maxY);
        _transform.SetScale(scale, scale);
        _transform.PostTranslate(x + _panX, y + _panY);
        ImageMatrix = _transform;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _gestures.Dispose();
            _pinch.Dispose();
            _transform.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class PinchListener(RecordingImageView owner) : ScaleGestureDetector.SimpleOnScaleGestureListener
    {
        private float _focusX, _focusY;

        public override bool OnScaleBegin(ScaleGestureDetector detector)
        {
            _focusX = detector.FocusX;
            _focusY = detector.FocusY;
            return true;
        }

        public override bool OnScale(ScaleGestureDetector detector)
        {
            owner.Pinch(detector.ScaleFactor, detector.FocusX, detector.FocusY, _focusX, _focusY);
            _focusX = detector.FocusX;
            _focusY = detector.FocusY;
            return true;
        }
    }
}
