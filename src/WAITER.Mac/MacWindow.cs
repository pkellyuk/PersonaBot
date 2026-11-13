using Avalonia.Controls;
using Avalonia.Media;

namespace Waiter.Mac;

public sealed class MacWindow : Window
{
    private readonly WaiterView _view;
    private bool _allowClose;

    public MacWindow(bool preview = false)
    {
        MacLog.Write("MacWindow.ctor enter");
        Title = "PersonaBot · Website tester";
        Width = 1360;
        Height = 860;
        MinWidth = 1000;
        MinHeight = 650;
        Background = new SolidColorBrush(Color.Parse("#0B1020"));
        _view = new WaiterView(new MacPlatform(), preview);
        _view.ShutdownCompleted += () =>
        {
            MacLog.Write("MacWindow shutdown completed");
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
                MacLog.Write("MacWindow requesting safe shutdown");
                _ = _view.ShutdownAsync();
            }
        };
        MacLog.Write("MacWindow.ctor exit");
    }
}
