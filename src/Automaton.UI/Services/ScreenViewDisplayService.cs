using System;
using System.IO;
using Avalonia.Media.Imaging;
using Automaton.Core.Services;

namespace Automaton.UI.Services;

public sealed class ScreenViewDisplayService : IDisposable
{
    private readonly object _lock = new();
    private bool _isDisposed;

    public event EventHandler<ScreenBitmapReadyEventArgs>? BitmapReady;

    public bool IsViewingActive { get; private set; }

    public void StartViewing()
    {
        lock (_lock)
        {
            if (_isDisposed)
            {
                return;
            }

            IsViewingActive = true;
        }
    }

    public void StopViewing()
    {
        lock (_lock)
        {
            IsViewingActive = false;
        }
    }

    public void ProcessFrame(byte[] jpegData, string sourceDeviceId, long timestampUtc)
    {
        lock (_lock)
        {
            if (_isDisposed)
            {
                AutomatonDebug.LogError("[ScreenViewDisplayService] ProcessFrame: service is disposed");
                return;
            }

            if (!IsViewingActive)
            {
                AutomatonDebug.LogError("[ScreenViewDisplayService] ProcessFrame: IsViewingActive is false");
                return;
            }

            try
            {
                AutomatonDebug.Log($"[ScreenViewDisplayService] ProcessFrame: decoding {jpegData.Length} bytes from {sourceDeviceId}");
                using var stream = new MemoryStream(jpegData);
                var bitmap = new Bitmap(stream);

                BitmapReady?.Invoke(this, new ScreenBitmapReadyEventArgs
                {
                    Bitmap = bitmap,
                    SourceDeviceId = sourceDeviceId,
                    TimestampUtc = timestampUtc
                });
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[ScreenViewDisplayService] ProcessFrame error: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            IsViewingActive = false;
        }
    }
}

public class ScreenBitmapReadyEventArgs : EventArgs
{
    public required Bitmap Bitmap { get; init; }
    public required string SourceDeviceId { get; init; }
    public required long TimestampUtc { get; init; }
}
