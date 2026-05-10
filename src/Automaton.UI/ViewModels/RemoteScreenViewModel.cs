using System;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Automaton.Core.Services;

namespace Automaton.UI.ViewModels;

public partial class RemoteScreenViewModel : ViewModelBase
{
    [ObservableProperty]
    private Bitmap? _screenBitmap;

    [ObservableProperty]
    private string _deviceName = string.Empty;

    [ObservableProperty]
    private bool _isViewingActive;

    [ObservableProperty]
    private int _frameSequence;

    [ObservableProperty]
    private long _lastFrameTimestampUtc;

    public void UpdateFrame(Bitmap bitmap, int sequence, long timestampUtc)
    {
        AutomatonDebug.Log($"[RemoteScreenViewModel] UpdateFrame: sequence={sequence}, timestamp={timestampUtc}, bitmap={bitmap?.PixelSize.Width}x{bitmap?.PixelSize.Height}");
        ScreenBitmap?.Dispose();
        ScreenBitmap = bitmap;
        FrameSequence = sequence;
        LastFrameTimestampUtc = timestampUtc;
        IsViewingActive = true;
    }

    public void ClearFrame()
    {
        ScreenBitmap?.Dispose();
        ScreenBitmap = null;
        FrameSequence = 0;
        LastFrameTimestampUtc = 0;
        IsViewingActive = false;
    }
}
