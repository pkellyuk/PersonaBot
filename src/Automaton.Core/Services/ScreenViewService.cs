#if WINDOWS
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Automaton.Core.Services;

public sealed class ScreenViewService : IDisposable
{
    private readonly object _captureLock = new();
    private Bitmap? _captureBitmap;
    private int _width;
    private int _height;
    private bool _isCapturing;
    private CancellationTokenSource? _captureCts;
    private int _compressQuality = 75;
    private int _frameSequence;
    private IntPtr _hdcScreen;
    private IntPtr _hdcMemDc;
    private IntPtr _hBitmap;
    private IntPtr _hOldBitmap;
    private int _lastPointerButtons;

    public event EventHandler<ScreenFrameReadyEventArgs>? FrameReady;

    public ScreenViewService()
    {
    }

    public void StartCapture(int width, int height, int compressQuality)
    {
        lock (_captureLock)
        {
            if (_isCapturing)
            {
                return;
            }

            try
            {
                _compressQuality = compressQuality;
                _frameSequence = 0;
                _lastPointerButtons = 0;

                var screenWidth = GetSystemMetrics(0);
                var screenHeight = GetSystemMetrics(1);

                _width = width > 0 ? width : screenWidth;
                _height = height > 0 ? height : screenHeight;

                _hdcScreen = CreateDC("DISPLAY", null, null, IntPtr.Zero);
                if (_hdcScreen == IntPtr.Zero)
                {
                    AutomatonDebug.LogError("[ScreenViewService] StartCapture: CreateDC failed");
                    return;
                }

                _hdcMemDc = CreateCompatibleDC(_hdcScreen);
                if (_hdcMemDc == IntPtr.Zero)
                {
                    AutomatonDebug.LogError("[ScreenViewService] StartCapture: CreateCompatibleDC failed");
                    DeleteDC(_hdcScreen);
                    return;
                }

                _hBitmap = CreateCompatibleBitmap(_hdcScreen, _width, _height);
                if (_hBitmap == IntPtr.Zero)
                {
                    AutomatonDebug.LogError("[ScreenViewService] StartCapture: CreateCompatibleBitmap failed");
                    DeleteDC(_hdcMemDc);
                    DeleteDC(_hdcScreen);
                    return;
                }

                _hOldBitmap = SelectObject(_hdcMemDc, _hBitmap);
                if (_hOldBitmap == IntPtr.Zero)
                {
                    AutomatonDebug.LogError("[ScreenViewService] StartCapture: SelectObject failed");
                    DeleteObject(_hBitmap);
                    DeleteDC(_hdcMemDc);
                    DeleteDC(_hdcScreen);
                    return;
                }

                _captureBitmap = new Bitmap(_width, _height, PixelFormat.Format32bppRgb);

                _isCapturing = true;
                _captureCts = new CancellationTokenSource();

                AutomatonDebug.Log($"[ScreenViewService] StartCapture: width={_width}, height={_height}, quality={_compressQuality}");

                Task.Run(() => CaptureLoop(_captureCts.Token));
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[ScreenViewService] StartCapture exception: {ex.Message}");
                _isCapturing = false;
            }
        }
    }

    public void StopCapture()
    {
        lock (_captureLock)
        {
            if (!_isCapturing)
            {
                return;
            }

            _isCapturing = false;
            _captureCts?.Cancel();
            _captureCts?.Dispose();
            _captureCts = null;

            if (_hOldBitmap != IntPtr.Zero)
            {
                SelectObject(_hdcMemDc, _hOldBitmap);
            }
            if (_hBitmap != IntPtr.Zero)
            {
                DeleteObject(_hBitmap);
            }
            if (_hdcMemDc != IntPtr.Zero)
            {
                DeleteDC(_hdcMemDc);
            }
            if (_hdcScreen != IntPtr.Zero)
            {
                DeleteDC(_hdcScreen);
            }

            _captureBitmap?.Dispose();
            _captureBitmap = null;
            _lastPointerButtons = 0;

            AutomatonDebug.Log("[ScreenViewService] StopCapture");
        }
    }

    public bool IsCapturing => _isCapturing;
    public int Width => _width;
    public int Height => _height;

    private async Task CaptureLoop(CancellationToken cancellationToken)
    {
        var targetIntervalMs = 1000 / 15;
        var lastTick = Environment.TickCount;

        while (!cancellationToken.IsCancellationRequested && _isCapturing)
        {
            try
            {
                var now = Environment.TickCount;
                var elapsed = now - lastTick;
                if (elapsed < targetIntervalMs)
                {
                    await Task.Delay((int)(targetIntervalMs - elapsed), cancellationToken);
                }
                lastTick = Environment.TickCount;

                CaptureFrame();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[ScreenViewService] CaptureLoop error: {ex.Message}");
            }
        }
    }

    private void CaptureFrame()
    {
        if (_captureBitmap == null)
        {
            AutomatonDebug.LogError("[ScreenViewService] CaptureFrame: _captureBitmap is null");
            return;
        }

        if (_hdcScreen == IntPtr.Zero)
        {
            AutomatonDebug.LogError("[ScreenViewService] CaptureFrame: _hdcScreen is IntPtr.Zero");
            return;
        }

        try
        {
            BitBlt(_hdcMemDc, 0, 0, _width, _height, _hdcScreen, 0, 0, 0x00CC0020);

            using (var graphics = Graphics.FromImage(_captureBitmap))
            {
                var hdc = graphics.GetHdc();
                try
                {
                    BitBlt(hdc, 0, 0, _width, _height, _hdcMemDc, 0, 0, 0x00CC0020);
                }
                finally
                {
                    graphics.ReleaseHdc(hdc);
                }
            }

            var jpegData = CompressJpeg(_captureBitmap);
            if (jpegData != null)
            {
                var seq = Interlocked.Increment(ref _frameSequence);
                FrameReady?.Invoke(this, new ScreenFrameReadyEventArgs
                {
                    Sequence = seq,
                    JpegData = jpegData,
                    Width = _width,
                    Height = _height,
                    TimestampUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
            }
            else
            {
                AutomatonDebug.LogError("[ScreenViewService] CaptureFrame: CompressJpeg returned null");
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ScreenViewService] CaptureFrame error: {ex.Message}");
        }
    }

    private byte[]? CompressJpeg(Bitmap bitmap)
    {
        try
        {
            using var ms = new MemoryStream();
            bitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
            return ms.ToArray();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ScreenViewService] CompressJpeg error: {ex.Message}");
            return null;
        }
    }

    public void ApplyPointerEvent(int x, int y, int buttons)
    {
        if (!_isCapturing)
        {
            return;
        }

        try
        {
            SetCursorPos(x, y);

            var changedButtons = _lastPointerButtons ^ buttons;
            if (changedButtons != 0)
            {
                uint mouseFlags = 0;
                if ((changedButtons & 1) != 0) mouseFlags |= (buttons & 1) != 0 ? 0x0002u : 0x0004u;
                if ((changedButtons & 2) != 0) mouseFlags |= (buttons & 2) != 0 ? 0x0020u : 0x0040u;
                if ((changedButtons & 4) != 0) mouseFlags |= (buttons & 4) != 0 ? 0x0008u : 0x0010u;

                if (mouseFlags != 0)
                {
                    mouse_event(mouseFlags, 0, 0, 0, UIntPtr.Zero);
                }
            }

            _lastPointerButtons = buttons;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ScreenViewService] ApplyPointerEvent error: {ex.Message}");
        }
    }

    public void ApplyKeyEvent(uint keysym, bool pressed)
    {
        if (!_isCapturing)
        {
            return;
        }

        try
        {
            var vk = KeysymToVirtualKey(keysym);
            if (vk != 0)
            {
                keybd_event((byte)vk, 0, pressed ? 0u : 2u, UIntPtr.Zero);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ScreenViewService] ApplyKeyEvent error: {ex.Message}");
        }
    }

    private static uint KeysymToVirtualKey(uint keysym)
    {
        if (keysym <= 0xFF)
        {
            return keysym;
        }

        return keysym switch
        {
            _ => 0
        };
    }

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, int dx, int dy, int dwData, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDC(string? lpszDriver, string? lpszDevice, string? lpszOutput, IntPtr lpInitData);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    public void Dispose()
    {
        StopCapture();
    }
}

public class ScreenFrameReadyEventArgs : EventArgs
{
    public int Sequence { get; set; }
    public byte[] JpegData { get; set; } = Array.Empty<byte>();
    public int Width { get; set; }
    public int Height { get; set; }
    public long TimestampUtc { get; set; }
}
#else
namespace Automaton.Core.Services;

public sealed class ScreenViewService : IDisposable
{
    public event EventHandler<ScreenFrameReadyEventArgs>? FrameReady;
    public bool IsCapturing => false;
    public int Width => 0;
    public int Height => 0;

    public void StartCapture(int width, int height, int compressQuality)
    {
        AutomatonDebug.Log("[ScreenViewService] StartCapture: not supported on this platform");
    }

    public void StopCapture()
    {
    }

    public void ApplyPointerEvent(int x, int y, int buttons)
    {
    }

    public void ApplyKeyEvent(uint keysym, bool pressed)
    {
    }

    public void Dispose()
    {
    }
}

public class ScreenFrameReadyEventArgs : EventArgs
{
    public int Sequence { get; set; }
    public byte[] JpegData { get; set; } = Array.Empty<byte>();
    public int Width { get; set; }
    public int Height { get; set; }
    public long TimestampUtc { get; set; }
}
#endif
