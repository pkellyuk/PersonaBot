using System;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// The VPS's screen as a touchpad (XADVPS.md §3.3, Operator's choice): the picture drawn with zoom and
/// pan, and - while the phone has control - a pointer this view draws itself, so it moves at once
/// instead of waiting for the next picture.
///
/// In control: one finger moves the pointer (relative, accelerated); tap = left click (a second tap
/// soon after makes a double click); tap then touch again and drag = drag with the button held;
/// two-finger tap = right click; two-finger drag = scroll; pinch = zoom the picture, which then
/// follows the pointer. Not in control: pinch and drag only look around the picture; double tap
/// fits it again.
///
/// Positions sent are VPS pixels, as the desktop's pane sends them; moves are sent at most about
/// 30 a second (button changes always), and the desktop merges runs of them.
/// </summary>
public sealed class VpsTouchpadView : View
{
    /// <summary>The pointer at a VPS pixel with these buttons held (1 left, 2 right, 4 middle).</summary>
    public event Action<int, int, int>? PointerSent;

    /// <summary>The wheel at the pointer; positive notches scroll up.</summary>
    public event Action<int, int, int>? WheelSent;

    private const float MaxZoom = 5f;
    private const long TapMaxMs = 250;
    private const long SecondTapWindowMs = 300;
    private const long TwoFingerTapMaxMs = 300;
    private const long MoveSendIntervalMs = 33;

    private readonly Paint _bitmapPaint = new() { FilterBitmap = true };
    private readonly Paint _pointerFill = new() { AntiAlias = true, Color = Color.White };
    private readonly Paint _pointerEdge = new() { AntiAlias = true, Color = Color.Black, StrokeWidth = 2f };
    private readonly Paint _aiFill = new() { AntiAlias = true, Color = Color.Rgb(79, 140, 255) };
    private readonly Paint _aiEdge = new() { AntiAlias = true, Color = Color.White };
    private readonly Paint _aiTagText = new() { AntiAlias = true, Color = Color.Rgb(10, 25, 50) };
    private readonly Paint _aiHalo = new() { AntiAlias = true, Color = Color.Rgb(98, 161, 255) };
    private readonly float _slop;
    private readonly float _scrollStepPx;
    private readonly float _density;

    private Bitmap? _bitmap;
    private int _screenWidth = 1280;
    private int _screenHeight = 800;
    private float _zoom = 1f;
    private float _focusX = 640;
    private float _focusY = 400;
    private float _pointerX = 640;
    private float _pointerY = 400;
    private bool _inControl;

    // Gesture state.
    private int _buttons;
    private long _downTime;
    private float _downX;
    private float _downY;
    private float _lastX;
    private float _lastY;
    private long _lastMoveTime;
    private bool _moved;
    private long _lastTapUpTime;
    private bool _secondTouch;
    private bool _dragging;
    private bool _twoFingers;
    private long _twoFingerStart;
    private bool _twoFingerMoved;
    private float _twoStartDistance;
    private float _twoLastDistance;
    private float _twoLastCentroidX;
    private float _twoLastCentroidY;
    private float _scrollRemainder;
    private bool _pinching;
    private long _lastSentTime;
    private bool _sendPending;

    public VpsTouchpadView(Context context)
        : base(context)
    {
        _density = context.Resources?.DisplayMetrics?.Density ?? 2f;
        _slop = ViewConfiguration.Get(context)?.ScaledTouchSlop ?? (int)(8 * _density);
        _scrollStepPx = 28 * _density;
        _pointerEdge.SetStyle(Paint.Style.Stroke);
        _aiEdge.SetStyle(Paint.Style.Stroke);
        _aiEdge.StrokeWidth = 1.5f * _density;
        _aiHalo.SetStyle(Paint.Style.Stroke);
        _aiHalo.StrokeWidth = 3 * _density;
        _aiTagText.TextSize = 10 * _density;
        _aiTagText.FakeBoldText = true;
        SetBackgroundColor(Color.Black);
    }

    /// <summary>While true, touches drive the VPS; otherwise they only look around the picture.</summary>
    public bool InControl
    {
        get => _inControl;
        set
        {
            if (_inControl == value)
            {
                return;
            }

            _inControl = value;
            _buttons = 0;
            _dragging = false;
            AutomatonDebug.LogInfo($"VpsTouchpadView.InControl: {value}");
            if (value)
            {
                // Start from the middle of the screen, where the pointer is put too.
                _pointerX = _screenWidth / 2f;
                _pointerY = _screenHeight / 2f;
                SendPointer(force: true);
            }

            Invalidate();
        }
    }

    public bool HasPicture => _bitmap != null;
    private (float X, float Y)? _guideMarker;
    private (float X, float Y)? _aiPointer;
    private (float X, float Y, long Time) _aiClick;
    private int _aiClickId;

    public void SetAiPointer(float x, float y, float clickX, float clickY, int clickId)
    {
        _aiPointer = (x, y);
        if (clickId != 0 && clickId != _aiClickId)
        {
            _aiClickId = clickId;
            _aiClick = (clickX, clickY, Android.OS.SystemClock.UptimeMillis());
        }
        Invalidate();
    }

    public void SetGuideMarker(double? x, double? y)
    {
        _guideMarker = x is >= 0 and <= 1 && y is >= 0 and <= 1 ? ((float)x.Value, (float)y.Value) : null;
        Invalidate();
    }

    public PointF? PicturePoint(double x, double y)
    {
        if (!HasPicture || Width == 0 || Height == 0) return null;
        var scale = Scale();
        var (left, top) = Offset();
        return new PointF(Math.Clamp(left + (float)x * _screenWidth * scale, 0, Width),
            Math.Clamp(top + (float)y * _screenHeight * scale, 0, Height));
    }

    /// <summary>Zoomed in: one finger pans the picture, so it is not free for swiping between screens.</summary>
    public bool IsZoomed => _zoom > 1.001f;

    /// <summary>A new picture; the view takes ownership and recycles the previous one.</summary>
    public void SetPicture(Bitmap bitmap, int screenWidth, int screenHeight)
    {
        var old = _bitmap;
        _bitmap = bitmap;
        if (screenWidth > 0 && screenHeight > 0 && (screenWidth != _screenWidth || screenHeight != _screenHeight))
        {
            _screenWidth = screenWidth;
            _screenHeight = screenHeight;
            _focusX = screenWidth / 2f;
            _focusY = screenHeight / 2f;
        }

        if (!ReferenceEquals(old, bitmap))
        {
            old?.Recycle();
        }

        Invalidate();
    }

    public void ClearPicture()
    {
        var old = _bitmap;
        _bitmap = null;
        _aiPointer = null;
        _aiClick = default;
        _aiClickId = 0;
        old?.Recycle();
        Invalidate();
    }

    /// <summary>Fits the whole screen again.</summary>
    public void ResetZoom()
    {
        _zoom = 1f;
        _focusX = _screenWidth / 2f;
        _focusY = _screenHeight / 2f;
        Invalidate();
    }

    // ---- Mapping between VPS pixels and this view ----

    private float FitScale() => Math.Min(Width / (float)_screenWidth, Height / (float)_screenHeight);

    private float Scale() => FitScale() * _zoom;

    private (float X, float Y) Offset()
    {
        var scale = Scale();
        if (_zoom <= 1.001f)
        {
            return ((Width - _screenWidth * scale) / 2f, (Height - _screenHeight * scale) / 2f);
        }

        ClampFocus();
        return (Width / 2f - _focusX * scale, Height / 2f - _focusY * scale);
    }

    /// <summary>Keeps the zoomed picture covering the view where it can.</summary>
    private void ClampFocus()
    {
        var scale = Scale();
        var halfW = Width / 2f / scale;
        var halfH = Height / 2f / scale;
        _focusX = halfW * 2 >= _screenWidth ? _screenWidth / 2f : Math.Clamp(_focusX, halfW, _screenWidth - halfW);
        _focusY = halfH * 2 >= _screenHeight ? _screenHeight / 2f : Math.Clamp(_focusY, halfH, _screenHeight - halfH);
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (Width == 0 || Height == 0)
        {
            return;
        }

        var scale = Scale();
        var (offsetX, offsetY) = Offset();
        var bitmap = _bitmap;
        if (bitmap != null && !bitmap.IsRecycled)
        {
            canvas.Save();
            canvas.Translate(offsetX, offsetY);
            canvas.Scale(scale * _screenWidth / bitmap.Width, scale * _screenHeight / bitmap.Height);
            canvas.DrawBitmap(bitmap, 0, 0, _bitmapPaint);
            canvas.Restore();
            if (_guideMarker is { } marker)
            {
                var x = offsetX + marker.X * (_screenWidth - 1) * scale;
                var y = offsetY + marker.Y * (_screenHeight - 1) * scale;
                using var halo = new Paint { AntiAlias = true, Color = Color.Rgb(115, 214, 196), StrokeWidth = 3 * _density };
                halo.SetStyle(Paint.Style.Stroke);
                canvas.DrawCircle(x, y, 15 * _density, halo);
                canvas.DrawCircle(x, y, 5 * _density, halo);
            }
            if (!_inControl && _aiPointer is { } ai)
            {
                var x = offsetX + ai.X * (_screenWidth - 1) * scale;
                var y = offsetY + ai.Y * (_screenHeight - 1) * scale;
                DrawAiClick(canvas, offsetX, offsetY, scale);
                DrawPointer(canvas, x, y, ai: true);
            }
        }

        if (_inControl)
        {
            DrawPointer(canvas, offsetX + _pointerX * scale, offsetY + _pointerY * scale);
        }
    }

    /// <summary>An arrow, tip at the point, a fixed size whatever the zoom.</summary>
    private void DrawPointer(Canvas canvas, float x, float y, bool ai = false)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return;
        var size = 18 * _density;
        using var path = new Android.Graphics.Path();
        path.MoveTo(x, y);
        path.LineTo(x, y + size);
        path.LineTo(x + size * 0.28f, y + size * 0.72f);
        path.LineTo(x + size * 0.5f, y + size * 1.1f);
        path.LineTo(x + size * 0.64f, y + size * 1.02f);
        path.LineTo(x + size * 0.44f, y + size * 0.66f);
        path.LineTo(x + size * 0.78f, y + size * 0.66f);
        path.Close();
        canvas.DrawPath(path, ai ? _aiFill : _pointerFill);
        canvas.DrawPath(path, ai ? _aiEdge : _pointerEdge);
        if (!ai) return;
        var tagX = Math.Clamp(x + 13 * _density, 0, Math.Max(0, Width - 20 * _density));
        var tagY = Math.Clamp(y + 13 * _density, 0, Math.Max(0, Height - 16 * _density));
        canvas.DrawRoundRect(tagX, tagY, tagX + 19 * _density, tagY + 15 * _density, 4 * _density, 4 * _density, _aiFill);
        canvas.DrawText("AI", tagX + 4 * _density, tagY + 11 * _density, _aiTagText);
    }

    private void DrawAiClick(Canvas canvas, float offsetX, float offsetY, float scale)
    {
        const int duration = 650;
        var age = Android.OS.SystemClock.UptimeMillis() - _aiClick.Time;
        if (_aiClickId == 0 || age >= duration) return;
        var progress = age / (float)duration;
        _aiHalo.Alpha = (int)(255 * (1 - progress));
        canvas.DrawCircle(offsetX + _aiClick.X * (_screenWidth - 1) * scale,
            offsetY + _aiClick.Y * (_screenHeight - 1) * scale, (7 + 17 * progress) * _density, _aiHalo);
        PostInvalidateOnAnimation();
    }

    // ---- Touch ----

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null)
        {
            return false;
        }

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                OnFirstDown(e);
                break;
            case MotionEventActions.PointerDown:
                OnSecondDown(e);
                break;
            case MotionEventActions.Move:
                if (_twoFingers && e.PointerCount >= 2)
                {
                    OnTwoFingerMove(e);
                }
                else if (!_twoFingers)
                {
                    OnOneFingerMove(e);
                }

                break;
            case MotionEventActions.PointerUp:
                OnSecondUp(e);
                break;
            case MotionEventActions.Up:
                OnLastUp(e);
                break;
            case MotionEventActions.Cancel:
                if (_buttons != 0)
                {
                    _buttons = 0;
                    SendPointer(force: true);
                }

                _dragging = false;
                _twoFingers = false;
                break;
        }

        return true;
    }

    private void OnFirstDown(MotionEvent e)
    {
        _downTime = e.EventTime;
        _downX = _lastX = e.GetX();
        _downY = _lastY = e.GetY();
        _lastMoveTime = e.EventTime;
        _moved = false;
        _twoFingers = false;
        _pinching = false;
        _secondTouch = _inControl && e.EventTime - _lastTapUpTime <= SecondTapWindowMs;
        _dragging = false;
    }

    private void OnOneFingerMove(MotionEvent e)
    {
        var x = e.GetX();
        var y = e.GetY();
        var dx = x - _lastX;
        var dy = y - _lastY;
        var dt = Math.Max(1, e.EventTime - _lastMoveTime);
        _lastX = x;
        _lastY = y;
        _lastMoveTime = e.EventTime;

        if (!_moved && Math.Abs(x - _downX) < _slop && Math.Abs(y - _downY) < _slop)
        {
            return;
        }

        _moved = true;
        if (!_inControl)
        {
            // Looking around a zoomed picture.
            if (_zoom > 1.001f)
            {
                var scale = Scale();
                _focusX -= dx / scale;
                _focusY -= dy / scale;
                Invalidate();
            }

            return;
        }

        // Tap, then touch again and drag: the left button is held for the drag.
        if (_secondTouch && !_dragging)
        {
            _dragging = true;
            _buttons = 1;
            SendPointer(force: true);
            AutomatonDebug.LogInfo("VpsTouchpadView: drag started");
        }

        // Relative, like a laptop's touchpad: a finger's width of movement is a small step; a
        // quick swipe goes further. Measured in screen pixels at the fitted size, so zooming in
        // makes the pointer finer, as it should.
        var speed = (float)Math.Sqrt(dx * dx + dy * dy) / dt / _density; // dip per ms
        var acceleration = 1f + Math.Clamp((speed - 0.3f) * 1.6f, 0f, 2.5f);
        var gain = 1.3f * acceleration / Scale();
        _pointerX = Math.Clamp(_pointerX + dx * gain, 0, _screenWidth - 1);
        _pointerY = Math.Clamp(_pointerY + dy * gain, 0, _screenHeight - 1);
        FollowPointer();
        SendPointer(force: false, eventTime: e.EventTime);
        Invalidate();
    }

    /// <summary>When zoomed in, keeps the pointer in view by moving the picture under it.</summary>
    private void FollowPointer()
    {
        if (_zoom <= 1.001f)
        {
            return;
        }

        var scale = Scale();
        var marginX = Width * 0.2f / scale;
        var marginY = Height * 0.2f / scale;
        var halfW = Width / 2f / scale;
        var halfH = Height / 2f / scale;
        if (_pointerX < _focusX - halfW + marginX)
        {
            _focusX = _pointerX + halfW - marginX;
        }
        else if (_pointerX > _focusX + halfW - marginX)
        {
            _focusX = _pointerX - halfW + marginX;
        }

        if (_pointerY < _focusY - halfH + marginY)
        {
            _focusY = _pointerY + halfH - marginY;
        }
        else if (_pointerY > _focusY + halfH - marginY)
        {
            _focusY = _pointerY - halfH + marginY;
        }
    }

    private void OnSecondDown(MotionEvent e)
    {
        if (e.PointerCount != 2)
        {
            return;
        }

        // A drag in progress ends cleanly before a two-finger gesture takes over.
        if (_dragging)
        {
            _dragging = false;
            _buttons = 0;
            SendPointer(force: true);
        }

        _twoFingers = true;
        _twoFingerStart = e.EventTime;
        _twoFingerMoved = false;
        _pinching = false;
        _scrollRemainder = 0;
        _twoStartDistance = _twoLastDistance = Distance(e);
        (_twoLastCentroidX, _twoLastCentroidY) = Centroid(e);
    }

    private void OnTwoFingerMove(MotionEvent e)
    {
        var distance = Distance(e);
        var (cx, cy) = Centroid(e);
        var dCentroidY = cy - _twoLastCentroidY;
        var dCentroidX = cx - _twoLastCentroidX;

        if (!_twoFingerMoved && (Math.Abs(distance - _twoStartDistance) > _slop * 2 || Math.Abs(dCentroidY) > _slop || Math.Abs(dCentroidX) > _slop))
        {
            _twoFingerMoved = true;
            // A pinch when the fingers mostly spread or close; a scroll when they mostly travel together.
            _pinching = Math.Abs(distance - _twoStartDistance) > _slop * 2;
        }

        if (_pinching)
        {
            var factor = distance / Math.Max(1f, _twoLastDistance);
            var newZoom = Math.Clamp(_zoom * factor, 1f, MaxZoom);
            if (Math.Abs(newZoom - _zoom) > 0.001f)
            {
                // Zoom about the fingers' midpoint.
                var scaleBefore = Scale();
                var (ox, oy) = Offset();
                var vpsX = (cx - ox) / scaleBefore;
                var vpsY = (cy - oy) / scaleBefore;
                _zoom = newZoom;
                var scaleAfter = Scale();
                _focusX = vpsX - (cx - Width / 2f) / scaleAfter;
                _focusY = vpsY - (cy - Height / 2f) / scaleAfter;
                if (_inControl)
                {
                    FollowPointer();
                }

                Invalidate();
            }
        }
        else if (_twoFingerMoved)
        {
            if (_inControl)
            {
                // Fingers up, page down - as on a phone or a laptop's touchpad.
                _scrollRemainder += dCentroidY;
                var notches = (int)(_scrollRemainder / _scrollStepPx);
                if (notches != 0)
                {
                    _scrollRemainder -= notches * _scrollStepPx;
                    WheelSent?.Invoke((int)_pointerX, (int)_pointerY, notches);
                }
            }
            else if (_zoom > 1.001f)
            {
                var scale = Scale();
                _focusX -= dCentroidX / scale;
                _focusY -= dCentroidY / scale;
                Invalidate();
            }
        }

        _twoLastDistance = distance;
        _twoLastCentroidX = cx;
        _twoLastCentroidY = cy;
    }

    private void OnSecondUp(MotionEvent e)
    {
        if (!_twoFingers)
        {
            return;
        }

        if (_inControl && !_twoFingerMoved && e.EventTime - _twoFingerStart <= TwoFingerTapMaxMs)
        {
            AutomatonDebug.LogInfo("VpsTouchpadView: two-finger tap - right click");
            SendClick(2);
        }

        // The finger left behind must not then be read as a tap or a move from where it started.
        _moved = true;
        _secondTouch = false;
    }

    private void OnLastUp(MotionEvent e)
    {
        var wasTwoFingers = _twoFingers;
        _twoFingers = false;
        if (wasTwoFingers)
        {
            FlushPointer();
            return;
        }

        if (_dragging)
        {
            _dragging = false;
            _buttons = 0;
            SendPointer(force: true);
            AutomatonDebug.LogInfo("VpsTouchpadView: drag ended");
            _lastTapUpTime = 0;
            return;
        }

        var quick = e.EventTime - _downTime <= TapMaxMs;
        if (!_moved && quick)
        {
            if (_inControl)
            {
                SendClick(1);
                _lastTapUpTime = e.EventTime;
            }
            else if (e.EventTime - _lastTapUpTime <= SecondTapWindowMs)
            {
                ResetZoom();
                _lastTapUpTime = 0;
            }
            else
            {
                _lastTapUpTime = e.EventTime;
            }

            return;
        }

        FlushPointer();
    }

    /// <summary>A click where the pointer is: the button down, then up.</summary>
    private void SendClick(int button)
    {
        _buttons = button;
        SendPointer(force: true);
        _buttons = 0;
        SendPointer(force: true);
    }

    private void SendPointer(bool force, long eventTime = 0)
    {
        var now = eventTime > 0 ? eventTime : Android.OS.SystemClock.UptimeMillis();
        if (!force && now - _lastSentTime < MoveSendIntervalMs)
        {
            _sendPending = true;
            return;
        }

        _lastSentTime = now;
        _sendPending = false;
        PointerSent?.Invoke((int)_pointerX, (int)_pointerY, _buttons);
    }

    /// <summary>Sends the pointer's last position if a throttled move is still owed.</summary>
    private void FlushPointer()
    {
        if (_sendPending)
        {
            SendPointer(force: true);
        }
    }

    private static float Distance(MotionEvent e)
    {
        var dx = e.GetX(0) - e.GetX(1);
        var dy = e.GetY(0) - e.GetY(1);
        return (float)Math.Sqrt(dx * dx + dy * dy);
    }

    private static (float X, float Y) Centroid(MotionEvent e) => ((e.GetX(0) + e.GetX(1)) / 2f, (e.GetY(0) + e.GetY(1)) / 2f);
}
