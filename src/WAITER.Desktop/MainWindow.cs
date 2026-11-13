using Avalonia.Controls;
using Avalonia.Media;

namespace Waiter;

/// <summary>The Windows window around the shared <see cref="WaiterView"/>. Closing saves the session first.</summary>
public sealed class MainWindow : Window
{
    private readonly WaiterView _view;
    private bool _allowClose;

    public MainWindow(bool preview = false, bool restartVm = false)
    {
        Title = "WAITER · Windows AI Tester";
        Width = 1440; Height = 940; MinWidth = 1000; MinHeight = 650;
        Background = new SolidColorBrush(Color.Parse("#0B1020"));
        Icon = AppIcon.Load();
        _view = new WaiterView(new WindowsPlatform(restartVm), preview);
        _view.ShutdownCompleted += () =>
        {
            _allowClose = true;
            Close();
        };
        Content = _view;
        Closing += (_, args) =>
        {
            if (_allowClose)
            {
                return;
            }
            args.Cancel = true;
            if (!_view.IsClosing)
            {
                _ = _view.ShutdownAsync();
            }
        };
    }
}
