using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private Border? _miniBrowserPane;
    private Image? _miniBrowserImage;
    private TextBlock? _miniBrowserStatus;
    private DispatcherTimer? _miniBrowserTimer;
    private int _miniBrowserGeneration;
    private bool _miniBrowserCapturing;

    private void AttachMiniBrowser(Grid host)
    {
        var title = new TextBlock { Text = "Firefox", FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center };
        var close = new Button { Content = Loc.Text("Close"), HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => HideMiniBrowser();
        var header = new DockPanel { Margin = new Thickness(8, 4) };
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(title);
        _miniBrowserImage = new Image { Stretch = Stretch.Uniform, MaxHeight = 240, IsHitTestVisible = false };
        _miniBrowserStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) };
        var body = new StackPanel();
        body.Children.Add(header);
        body.Children.Add(_miniBrowserStatus);
        body.Children.Add(_miniBrowserImage);
        _miniBrowserPane = new Border { Child = body, Background = Brush("#0B1222"), IsVisible = false };
        host.RowDefinitions = new RowDefinitions("Auto,*");
        Grid.SetRow(host.Children[0], 1);
        host.Children.Add(_miniBrowserPane);
    }

    private async Task<bool> OpenMiniBrowserAsync(string chatId, CancellationToken token) =>
        await Dispatcher.UIThread.InvokeAsync(() => ShowMiniBrowser(chatId), DispatcherPriority.Normal, token);

    private bool CanShowMiniBrowser(string chatId) =>
        !_closing && !_booting && !_vmChanging && !_switchingChat && _vm != null &&
        _chatWindow is { IsVisible: true, WindowState: not WindowState.Minimized } &&
        _chatStore?.ActiveId == chatId && CurrentProfile.AccountStyle == GuestAccountStyle.Debian &&
        (!OpenBotHasOwnScreen || OpenBotOnMainDisplay);

    private bool ShowMiniBrowser(string chatId)
    {
        if (_miniBrowserPane == null || !CanShowMiniBrowser(chatId)) return false;
        if (_miniBrowserPane.IsVisible) return true;
        var vm = _vm!;
        var user = CurrentScreenAccount().User;
        MiniBrowserCapture.WindowFrame? pinned = null;
        var generation = ++_miniBrowserGeneration;
        _miniBrowserPane.IsVisible = true;
        if (_miniBrowserStatus != null)
        {
            _miniBrowserStatus.Text = Loc.Text("Waiting for Firefox…");
            _miniBrowserStatus.IsVisible = true;
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _miniBrowserTimer = timer;
        timer.Tick += async (_, _) => await RefreshAsync();
        timer.Start();
        _ = RefreshAsync();
        return true;

        async Task RefreshAsync()
        {
            if (generation != _miniBrowserGeneration) return;
            if (!CanShowMiniBrowser(chatId) || !ReferenceEquals(_vm, vm) || CurrentScreenAccount().User != user)
            {
                HideMiniBrowser();
                return;
            }
            if (_miniBrowserCapturing) return;
            _miniBrowserCapturing = true;
            try
            {
                // Don't cancel the shared serial shell when the window closes. Invalidate the result instead.
                var frame = await MiniBrowserCapture.ReadAsync(vm.Shell, user, pinned);
                if (generation != _miniBrowserGeneration) return;
                if (!CanShowMiniBrowser(chatId) || !ReferenceEquals(_vm, vm) || CurrentScreenAccount().User != user)
                {
                    HideMiniBrowser();
                    return;
                }
                if (_miniBrowserImage == null || _miniBrowserStatus == null) return;
                Bitmap? bitmap = null;
                if (frame != null)
                {
                    pinned = frame;
                    using var buffer = new MemoryStream(frame.Png, writable: false);
                    bitmap = new Bitmap(buffer);
                }
                var old = _miniBrowserImage.Source as IDisposable;
                _miniBrowserImage.Source = bitmap;
                old?.Dispose();
                _miniBrowserStatus.IsVisible = bitmap == null;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Firefox mini-chat capture: {ex.GetType().Name}");
                if (generation == _miniBrowserGeneration) HideMiniBrowser();
            }
            finally { _miniBrowserCapturing = false; }
        }
    }

    private void HideMiniBrowser()
    {
        ++_miniBrowserGeneration;
        _miniBrowserTimer?.Stop();
        _miniBrowserTimer = null;
        if (_miniBrowserPane != null) _miniBrowserPane.IsVisible = false;
        if (_miniBrowserImage != null)
        {
            var old = _miniBrowserImage.Source as IDisposable;
            _miniBrowserImage.Source = null;
            old?.Dispose();
        }
    }
}
