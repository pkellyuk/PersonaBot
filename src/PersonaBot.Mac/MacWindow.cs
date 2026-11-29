using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PersonaBot.Mascot;

namespace PersonaBot.Mac;

public sealed class MacWindow : Window
{
    private readonly VmWorkspace _view;
    private readonly MascotLayer _mascots = new();
    private readonly MascotCompanion _companion;
    private bool _allowClose;
    private bool _tourRunning;

    public MacWindow(bool preview = false)
    {
        MacLog.Write("MacWindow.ctor enter");
        Title = Brand.WindowTitle;
        Width = 1360;
        Height = 860;
        MinWidth = 1000;
        MinHeight = 650;
        Background = new SolidColorBrush(Color.Parse("#0B1020"));
        // The bundle's .icns gives the Dock icon; this covers runs outside the .app (dotnet run).
        Icon = AppIcon.Load();
        _view = new VmWorkspace(() => new MacPlatform(), preview);
        HelperBotMode.Load(_view.SharedSettings);
        _companion = new MascotCompanion(_mascots, this, () => _view.ActiveView?.CurrentPersona, () => _view.ActiveView);
        Content = new Panel { Children = { _view, _mascots } };
        Opened += (_, _) =>
        {
            HelperBotMode.Changed += OnHelperModeChanged;
            ApplyHelperMode();
        };
        Closed += (_, _) =>
        {
            HelperBotMode.Changed -= OnHelperModeChanged;
            _companion.Stop();
        };
        AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.Key == Key.Tab && args.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                _view.SelectNextTab(args.KeyModifiers.HasFlag(KeyModifiers.Shift));
                args.Handled = true;
                return;
            }
            if (args.Key != Key.F1) return;
            if (args.KeyModifiers == KeyModifiers.Shift)
                HelperBotMode.Set(HelperBotMode.Next(HelperBotMode.Current), _view.SharedSettings, save: !preview);
            else if (args.KeyModifiers == KeyModifiers.None)
                _ = RunMascotTourAsync();
            else return;
            args.Handled = true;
        }, RoutingStrategies.Tunnel);
        _view.ShutdownCompleted += () =>
        {
            MacLog.Write("MacWindow shutdown completed");
            _allowClose = true;
            Close();
        };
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

    private void OnHelperModeChanged(string mode) => Dispatcher.UIThread.Post(ApplyHelperMode);

    private void ApplyHelperMode()
    {
        var mode = HelperBotMode.Current;
        _mascots.Quiet = _companion.Quiet = mode == HelperBotMode.Quiet;
        if (mode == HelperBotMode.Off)
            _companion.Stop();
        else if (IsVisible && !_view.IsClosing && !_tourRunning)
            _companion.Start();
    }

    private async Task RunMascotTourAsync()
    {
        if (_tourRunning || _view.IsClosing) return;
        _tourRunning = true;
        _companion.Stop();
        try
        {
            await MascotTour.RunAsync(_mascots, this, _view.ActiveView?.CurrentPersona, _view.ActiveView?.AllPersonas);
        }
        catch (Exception ex)
        {
            MacLog.Write("Mascot tour failed: " + ex);
        }
        finally
        {
            _tourRunning = false;
            ApplyHelperMode();
        }
    }
}
