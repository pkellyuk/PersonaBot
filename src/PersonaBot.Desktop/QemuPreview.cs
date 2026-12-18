using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace PersonaBot;

// Per-VM BGRA surface published by the Windows EGL display. An old QEMU never
// publishes a sequence number, so the normal screen capture remains available.
internal sealed class QemuPreview : IDisposable
{
    private const int Length = 320 * 200 * 4;
    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte[] _pixels = new byte[Length];
    private bool _disposed;
    public string Name { get; } = "Local\\PersonaBotPreview-" + Guid.NewGuid().ToString("N");

    private QemuPreview()
    {
        _map = MemoryMappedFile.CreateNew(Name, Length + 4);
        try { _view = _map.CreateViewAccessor(); }
        catch { _map.Dispose(); throw; }
    }

    public static QemuPreview? TryCreate()
    {
        try { return new QemuPreview(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            System.Diagnostics.Trace.TraceWarning($"GPU preview unavailable: {e.Message}");
            return null;
        }
    }

    public SKBitmap? Read()
    {
        lock (_pixels)
        {
            if (_disposed) return null;
            for (int i = 0; i < 3; i++)
            {
                int version = _view.ReadInt32(0);
                if (version == 0) return null;
                if ((version & 1) != 0) continue;
                Thread.MemoryBarrier();
                _view.ReadArray(4, _pixels, 0, Length);
                Thread.MemoryBarrier();
                if (version != _view.ReadInt32(0)) continue;
                var frame = new SKBitmap(320, 200, SKColorType.Bgra8888, SKAlphaType.Opaque);
                Marshal.Copy(_pixels, 0, frame.GetPixels(), Length);
                return frame;
            }
            return null;
        }
    }

    public void Dispose()
    {
        lock (_pixels)
        {
            if (_disposed) return;
            _disposed = true;
            _view.Dispose();
            _map.Dispose();
        }
    }
}
