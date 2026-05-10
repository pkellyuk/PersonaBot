using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Controls.ApplicationLifetimes;

namespace Automaton.UI.Views;

public partial class RemoteScreenView : UserControl
{
    private int _pointerButtons;

    public RemoteScreenView()
    {
        InitializeComponent();
    }

    private async void OnStopViewingClick(object? sender, RoutedEventArgs e)
    {
        if (TryGetMainViewModel() is ViewModels.MainWindowViewModel mainVm)
        {
            await mainVm.StopScreenViewAsync();
        }
    }

    private async void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (this.DataContext is not ViewModels.RemoteScreenViewModel screenVm ||
            TryGetMainViewModel() is not ViewModels.MainWindowViewModel mainVm ||
            !TryMapPointerToRemote(screenVm, e.GetPosition(ScreenImage), out var x, out var y))
        {
            return;
        }

        Focus();
        ViewportBorder.Focus();
        _pointerButtons = GetButtonsMask(e.GetCurrentPoint(ScreenImage).Properties);
        await mainVm.SendScreenPointerInputAsync(x, y, _pointerButtons);
        e.Handled = true;
    }

    private async void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (this.DataContext is not ViewModels.RemoteScreenViewModel screenVm ||
            TryGetMainViewModel() is not ViewModels.MainWindowViewModel mainVm ||
            !TryMapPointerToRemote(screenVm, e.GetPosition(ScreenImage), out var x, out var y))
        {
            return;
        }

        var buttons = GetButtonsMask(e.GetCurrentPoint(ScreenImage).Properties);
        _pointerButtons = buttons;
        await mainVm.SendScreenPointerInputAsync(x, y, buttons);
    }

    private async void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (this.DataContext is not ViewModels.RemoteScreenViewModel screenVm ||
            TryGetMainViewModel() is not ViewModels.MainWindowViewModel mainVm ||
            !TryMapPointerToRemote(screenVm, e.GetPosition(ScreenImage), out var x, out var y))
        {
            return;
        }

        _pointerButtons = 0;
        await mainVm.SendScreenPointerInputAsync(x, y, 0);
        e.Handled = true;
    }

    private async void OnRemoteScreenKeyDown(object? sender, KeyEventArgs e)
    {
        if (TryGetMainViewModel() is not ViewModels.MainWindowViewModel mainVm)
        {
            return;
        }

        var keysym = ToVirtualKey(e.Key);
        if (keysym == 0)
        {
            return;
        }

        await mainVm.SendScreenKeyInputAsync(keysym, true);
        e.Handled = true;
    }

    private async void OnRemoteScreenKeyUp(object? sender, KeyEventArgs e)
    {
        if (TryGetMainViewModel() is not ViewModels.MainWindowViewModel mainVm)
        {
            return;
        }

        var keysym = ToVirtualKey(e.Key);
        if (keysym == 0)
        {
            return;
        }

        await mainVm.SendScreenKeyInputAsync(keysym, false);
        e.Handled = true;
    }

    private ViewModels.MainWindowViewModel? TryGetMainViewModel()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        // Desktop: TopLevel is a Window with DataContext set
        if (topLevel is Window window && window.DataContext is ViewModels.MainWindowViewModel mainVm)
        {
            return mainVm;
        }
        // Android/Mobile: TopLevel may not be a Window, try DataContext directly
        if (topLevel?.DataContext is ViewModels.MainWindowViewModel vm)
        {
            return vm;
        }
        return null;
    }

    private bool TryMapPointerToRemote(ViewModels.RemoteScreenViewModel screenVm, Avalonia.Point point, out int remoteX, out int remoteY)
    {
        remoteX = 0;
        remoteY = 0;

        if (screenVm.ScreenBitmap is not Bitmap bitmap ||
            ScreenImage.Bounds.Width <= 0 ||
            ScreenImage.Bounds.Height <= 0)
        {
            return false;
        }

        var imageBounds = GetRenderedImageBounds(bitmap);
        if (!imageBounds.Contains(point))
        {
            return false;
        }

        var normalizedX = (point.X - imageBounds.X) / imageBounds.Width;
        var normalizedY = (point.Y - imageBounds.Y) / imageBounds.Height;

        remoteX = Math.Clamp((int)Math.Round(normalizedX * (bitmap.PixelSize.Width - 1)), 0, bitmap.PixelSize.Width - 1);
        remoteY = Math.Clamp((int)Math.Round(normalizedY * (bitmap.PixelSize.Height - 1)), 0, bitmap.PixelSize.Height - 1);
        return true;
    }

    private Rect GetRenderedImageBounds(Bitmap bitmap)
    {
        var availableWidth = ScreenImage.Bounds.Width;
        var availableHeight = ScreenImage.Bounds.Height;
        var sourceWidth = bitmap.PixelSize.Width;
        var sourceHeight = bitmap.PixelSize.Height;

        var scale = Math.Min(availableWidth / sourceWidth, availableHeight / sourceHeight);
        var renderWidth = sourceWidth * scale;
        var renderHeight = sourceHeight * scale;
        var offsetX = (availableWidth - renderWidth) / 2;
        var offsetY = (availableHeight - renderHeight) / 2;

        return new Rect(offsetX, offsetY, renderWidth, renderHeight);
    }

    private static int GetButtonsMask(PointerPointProperties properties)
    {
        var buttons = 0;
        if (properties.IsLeftButtonPressed)
        {
            buttons |= 1;
        }

        if (properties.IsMiddleButtonPressed)
        {
            buttons |= 2;
        }

        if (properties.IsRightButtonPressed)
        {
            buttons |= 4;
        }

        return buttons;
    }

    private static uint ToVirtualKey(Key key)
    {
        if (key >= Key.A && key <= Key.Z)
        {
            return 0x41u + (uint)(key - Key.A);
        }

        if (key >= Key.D0 && key <= Key.D9)
        {
            return 0x30u + (uint)(key - Key.D0);
        }

        if (key >= Key.NumPad0 && key <= Key.NumPad9)
        {
            return 0x60u + (uint)(key - Key.NumPad0);
        }

        return key switch
        {
            Key.LeftShift or Key.RightShift => 0x10,
            Key.LeftCtrl or Key.RightCtrl => 0x11,
            Key.LeftAlt or Key.RightAlt => 0x12,
            Key.LWin or Key.RWin => 0x5B,
            Key.Space => 0x20,
            Key.Enter => 0x0D,
            Key.Back => 0x08,
            Key.Tab => 0x09,
            Key.Escape => 0x1B,
            Key.Delete => 0x2E,
            Key.Insert => 0x2D,
            Key.Home => 0x24,
            Key.End => 0x23,
            Key.PageUp => 0x21,
            Key.PageDown => 0x22,
            Key.Left => 0x25,
            Key.Up => 0x26,
            Key.Right => 0x27,
            Key.Down => 0x28,
            Key.OemMinus => 0xBD,
            Key.OemPlus => 0xBB,
            Key.OemComma => 0xBC,
            Key.OemPeriod => 0xBE,
            Key.Oem2 => 0xBF,
            Key.Oem3 => 0xC0,
            Key.Oem4 => 0xDB,
            Key.Oem5 => 0xDC,
            Key.Oem6 => 0xDD,
            Key.Oem7 => 0xDE,
            Key.OemSemicolon => 0xBA,
            Key.Multiply => 0x6A,
            Key.Add => 0x6B,
            Key.Separator => 0x6C,
            Key.Subtract => 0x6D,
            Key.Decimal => 0x6E,
            Key.Divide => 0x6F,
            Key.F1 => 0x70,
            Key.F2 => 0x71,
            Key.F3 => 0x72,
            Key.F4 => 0x73,
            Key.F5 => 0x74,
            Key.F6 => 0x75,
            Key.F7 => 0x76,
            Key.F8 => 0x77,
            Key.F9 => 0x78,
            Key.F10 => 0x79,
            Key.F11 => 0x7A,
            Key.F12 => 0x7B,
            _ => 0
        };
    }
}
