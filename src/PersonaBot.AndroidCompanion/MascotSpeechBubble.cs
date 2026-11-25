using Android.Content;
using Android.Graphics;
using Android.Widget;

namespace PersonaBot;

internal sealed class MascotSpeechBubble(Context context, Color fill, int tail) : TextView(context)
{
    private readonly Paint _paint = new(PaintFlags.AntiAlias) { Color = fill };
    private readonly global::Android.Graphics.Path _path = new();
    private bool _above;
    private float _tailX;

    public void SetFill(Color colour)
    {
        _paint.Color = colour;
        Invalidate();
    }

    public void PointAt(float x, bool above)
    {
        if (_tailX == x && _above == above) return;
        _tailX = x;
        _above = above;
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        var top = _above ? 0 : tail;
        var bottom = Height - (_above ? tail : 0);
        canvas.DrawRoundRect(0, top, Width, bottom, tail * 1.35f, tail * 1.35f, _paint);
        var x = Math.Clamp(_tailX, Math.Min(tail * 2, Width / 2f), Math.Max(Width - tail * 2, Width / 2f));
        _path.Reset();
        _path.MoveTo(x - tail, _above ? bottom - 1 : top + 1);
        _path.LineTo(x, _above ? Height : 0);
        _path.LineTo(x + tail, _above ? bottom - 1 : top + 1);
        _path.Close();
        canvas.DrawPath(_path, _paint);
        base.OnDraw(canvas);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _paint.Dispose(); _path.Dispose(); }
        base.Dispose(disposing);
    }
}
