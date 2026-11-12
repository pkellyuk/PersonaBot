using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Automaton.Core.Services.ComputerUse;
using MouseButton = Automaton.Core.Services.ComputerUse.MouseButton;

namespace Waiter;

public sealed class MainWindow : Window
{
    private readonly bool _preview;
    private Settings _settings = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _run;
    private QemuRuntime? _vm;
    private GuestComputer? _computer;
    private GuestTools? _tools;
    private TestingChat? _chat;
    private readonly TextBlock _status = new() { Text = "Let's set up your testing computer", Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _error = new() { Foreground = Brushes.Salmon, TextWrapping = TextWrapping.Wrap };
    private readonly Image _screen = new() { Stretch = Stretch.Uniform, Focusable = true };
    private readonly StackPanel _messages = new() { Spacing = 12, Margin = new Thickness(16) };
    private readonly TextBox _prompt = new() { PlaceholderText = "Which website shall we test?", AcceptsReturn = true, MinHeight = 70, MaxHeight = 150, TextWrapping = TextWrapping.Wrap };
    private readonly Button _send = new() { Content = "Start testing", IsEnabled = false };
    private readonly Button _stop = new() { Content = "Stop", IsEnabled = false };
    private readonly StringBuilder _transcript = new();
    private ScrollViewer? _scroll;
    private int _wizardPage;
    private StackPanel? _wizardForm;
    private Control? _workspace;
    private bool _closing;
    private bool _allowClose;
    private bool _booting;
    private readonly ComboBox _provider = new() { ItemsSource = new[] { "OpenAI-compatible", "OpenAI Responses" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _url = new();
    private readonly TextBox _model = new() { PlaceholderText = "Your vision-capable model ID" };
    private readonly TextBox _apiKey = new() { PasswordChar = '●', PlaceholderText = "API key (encrypted for your Windows account)" };
    private readonly TextBox _qemu = new();
    private readonly NumericUpDown _cpus = new() { Minimum = 1, Maximum = 256 };
    private readonly NumericUpDown _ram = new() { Minimum = 1024, Maximum = 131072, Increment = 1024 };
    private readonly NumericUpDown _disk = new() { Minimum = 4, Maximum = 512 };

    public MainWindow(bool preview = false)
    {
        _preview = preview;
        Title = "WAITER · Windows AI Tester";
        Width = 1440; Height = 940; MinWidth = 1000; MinHeight = 650;
        Background = new SolidColorBrush(Color.Parse("#10151D"));
        try { _settings = Settings.Load(); }
        catch (Exception ex) { _error.Text = "Settings could not be read: " + ex.Message; }
        if (preview) _settings = new Settings { Model = "preview-unused", SetupComplete = true };
        _url.Text = _settings.BaseUrl; _model.Text = _settings.Model; _qemu.Text = _settings.QemuPath;
        _cpus.Value = _settings.CpuCount; _ram.Value = _settings.MemoryMb; _disk.Value = _settings.DiskGb;
        _provider.SelectedIndex = _settings.ProviderType == "openai-responses" ? 1 : 0;
        _send.Click += async (_, _) => await SendAsync();
        _stop.Click += (_, _) => { _run?.Cancel(); _tools?.Session.End("Stopped by the operator"); };
        Opened += async (_, _) =>
        {
            if (_settings.SetupComplete) { ShowWorkspace(); await BootAsync(); }
            else ShowWizard();
        };
        Closing += (_, args) =>
        {
            if (_allowClose) return;
            args.Cancel = true;
            if (!_closing) { _closing = true; _ = CloseSafelyAsync(); }
        };
    }
    private static TextBlock Label(string text) => new() { Text = text, FontSize = 14, Margin = new Thickness(0, 8, 0, 3), Foreground = Brushes.LightGray };
    private static Button Button(string text, Action action)
    {
        var button = new Button { Content = text, Padding = new Thickness(20, 10) };
        button.Click += (_, _) => action();
        return button;
    }
    private void ShowWizard()
    {
        _wizardForm?.Children.Clear();
        var form = new StackPanel { Width = 560, Spacing = 12, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        _wizardForm = form;
        form.Children.Add(new TextBlock { Text = "WAITER", FontSize = 42, FontWeight = FontWeight.Bold });
        form.Children.Add(new TextBlock { Text = _wizardPage == 0 ? "Your AI website tester, ready to work." : "Your own separate Linux testing computer.", FontSize = 22 });
        if (_wizardPage == 0)
        {
            form.Children.Add(Label("1 / 2 · Connect your AI provider"));
            form.Children.Add(_provider); form.Children.Add(Label("API base URL")); form.Children.Add(_url);
            form.Children.Add(Label("Vision-capable model")); form.Children.Add(_model);
            form.Children.Add(Label("API key")); form.Children.Add(_apiKey);
            form.Children.Add(new TextBlock { Text = "WAITER calls your provider from Windows. Screenshots and tool results are sent to that provider; all agent actions stay inside Linux. Provider usage is billed by your provider.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray });
            form.Children.Add(Button("Continue →", () => { _wizardPage = 1; _error.Text = ""; Content = null; ShowWizard(); }));
        }
        else
        {
            form.Children.Add(Label("2 / 2 · Testing computer"));
            form.Children.Add(Label("QEMU executable")); form.Children.Add(_qemu);
            form.Children.Add(Label("Virtual CPUs")); form.Children.Add(_cpus);
            form.Children.Add(Label("RAM · MB")); form.Children.Add(_ram);
            form.Children.Add(Label("Persistent disk · GB")); form.Children.Add(_disk);
            form.Children.Add(new TextBlock { Text = "1280 × 800 desktop · software emulation · no Hyper-V changes. Setup downloads Linux and Firefox. No shared Windows folders or host tools. Standard VM networking supports public and local development sites.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            buttons.Children.Add(Button("← Provider", () => { _wizardPage = 0; Content = null; ShowWizard(); }));
            buttons.Children.Add(Button("Let's go →", async () =>
            {
                try
                {
                    _settings.ProviderType = _provider.SelectedIndex == 1 ? "openai-responses" : "openai-compatible";
                    _settings.BaseUrl = _url.Text?.Trim() ?? ""; _settings.Model = _model.Text?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(_apiKey.Text)) _settings.ApiKey = _apiKey.Text;
                    _settings.QemuPath = _qemu.Text?.Trim() ?? "";
                    _settings.CpuCount = (int)(_cpus.Value ?? 2); _settings.MemoryMb = (int)(_ram.Value ?? 4096); _settings.DiskGb = (int)(_disk.Value ?? 10);
                    _settings.Validate(); _settings.Save();
                    Content = null; ShowWorkspace(); await BootAsync();
                }
                catch (Exception ex) { _error.Text = ex.Message; }
            }));
            form.Children.Add(buttons);
        }
        form.Children.Add(_error);
        Content = new ScrollViewer { Content = form, Padding = new Thickness(30) };
    }
    private void ShowWorkspace()
    {
        _wizardForm?.Children.Clear();
        if (_workspace != null) { Content = _workspace; return; }
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(16) };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var settingsButton = Button("Setup", async () =>
        {
            if (_booting || _run != null) { _status.Text = "Wait for setup or stop the current test before changing settings."; return; }
            if (_vm != null)
            {
                await _vm.DisposeAsync(); _vm = null; _chat?.Dispose(); _chat = null;
                _tools?.Session.Dispose(); _tools = null; _computer = null; _send.IsEnabled = false;
            }
            Content = null; ShowWizard();
        });
        DockPanel.SetDock(settingsButton, Dock.Right); header.Children.Add(settingsButton);
        var brand = new StackPanel { Spacing = 3 };
        brand.Children.Add(new TextBlock { Text = "WAITER  /  Windows AI Tester", FontSize = 23, FontWeight = FontWeight.SemiBold });
        brand.Children.Add(_status); header.Children.Add(brand); root.Children.Add(header);
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("3*,2*"), ColumnSpacing = 16 }; Grid.SetRow(body, 1);
        var desktop = new Border { Background = Brushes.Black, CornerRadius = new CornerRadius(10), Child = _screen, ClipToBounds = true };
        body.Children.Add(desktop);
        var chat = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto"), RowSpacing = 10 }; Grid.SetColumn(chat, 1);
        _scroll = new ScrollViewer { Content = _messages }; chat.Children.Add(_scroll);
        Grid.SetRow(_prompt, 1); chat.Children.Add(_prompt);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        actions.Children.Add(_send); actions.Children.Add(_stop);
        actions.Children.Add(Button("Save report", () =>
        {
            var folder = Path.Combine(Settings.Root, "Reports"); Directory.CreateDirectory(folder);
            var report = Path.Combine(folder, DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
            File.WriteAllText(report, _transcript.ToString()); _status.Text = "Report saved: " + report;
        }));
        Grid.SetRow(actions, 2); chat.Children.Add(actions); body.Children.Add(chat); root.Children.Add(body); _workspace = root; Content = root;
        _screen.PointerPressed += (_, e) =>
        {
            if (_computer == null || _run != null) return;
            _screen.Focus(); var p = e.GetPosition(_screen);
            var scale = Math.Min(_screen.Bounds.Width / 1280, _screen.Bounds.Height / 800);
            var x = (p.X - (_screen.Bounds.Width - 1280 * scale) / 2) / scale;
            var y = (p.Y - (_screen.Bounds.Height - 800 * scale) / 2) / scale;
            var button = e.GetCurrentPoint(_screen).Properties.IsRightButtonPressed ? MouseButton.Right : MouseButton.Left;
            if (x >= 0 && x < 1280 && y >= 0 && y < 800)
                _ = Task.Run(() => _computer.Click(new ScreenPoint((int)x, (int)y), button));
        };
        _screen.TextInput += (_, e) => { if (_computer != null && _run == null && e.Text != null) _ = Task.Run(() => _computer.TypeText(e.Text)); };
        _screen.KeyDown += (_, e) =>
        {
            if (_computer == null || _run != null) return;
            var special = e.Key is Key.Return or Key.Escape or Key.Back or Key.Delete or Key.Tab or Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageDown or Key.PageUp;
            if (!special && !e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
            var key = e.Key switch { Key.Return => "enter", Key.Escape => "esc", Key.Back => "backspace", Key.PageDown => "pagedown", Key.PageUp => "pageup", _ => e.Key.ToString().ToLowerInvariant() };
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) key = "ctrl+" + key;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) key = "alt+" + key;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) key = "shift+" + key;
            _ = Task.Run(() => { try { _computer.PressKeys(key); } catch { } }); e.Handled = true;
        };
        _screen.PointerWheelChanged += (_, e) =>
        {
            if (_computer != null && _run == null)
                _ = Task.Run(() => _computer.Scroll(_computer.GetCursorPosition(), (int)Math.Round(e.Delta.Y)));
        };
    }
    private void SetStatus(string text) => Dispatcher.UIThread.Post(() => _status.Text = text);
    private async Task BootAsync()
    {
        _booting = true;
        try
        {
            _settings.Validate();
            await VmImage.PrepareAsync(_settings, SetStatus, _lifetime.Token);
            _vm = new QemuRuntime(Settings.VmDirectory);
            _vm.DisplayReady += () => _ = RefreshScreenAsync();
            SetStatus("Booting your Linux testing computer…");
            await _vm.StartAsync(_settings, _lifetime.Token);
            _computer = new GuestComputer(_vm); _tools = new GuestTools(_computer, _vm.Shell);
            await GuestBrowser.EnsureAsync(_vm.Shell, SetStatus, _lifetime.Token);
            _chat = new TestingChat(_settings, _tools);
            _settings.SetupComplete = true;
            if (!_preview) _settings.Save();
            _send.IsEnabled = !_preview; SetStatus("Ready · Linux guest only · " + _settings.CpuCount + " CPUs · 1280 × 800" + (_preview ? " · Preview (AI disabled)" : ""));
            AddMessage("WAITER", _preview ? "Desktop preview: no provider calls are made. Close and reopen normally to configure your AI provider." : "Let's go. Which website are we testing, and which journeys matter most?");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            SetStatus("Setup needs attention: " + ex.Message);
            AddMessage("Setup", ex.Message);
            if (_vm != null) { await _vm.DisposeAsync(); _vm = null; }
        }
        finally { _booting = false; }
    }
    private async Task RefreshScreenAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested && _vm != null)
            {
                var bytes = await _vm.CaptureAsync(_lifetime.Token);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var old = _screen.Source as Bitmap;
                    _screen.Source = new Bitmap(new MemoryStream(bytes)); old?.Dispose();
                });
                await Task.Delay(500, _lifetime.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetStatus("Desktop feed stopped: " + ex.Message); }
    }
    private void AddMessage(string role, string text) => Dispatcher.UIThread.Post(() =>
    {
        _transcript.AppendLine(role + ": " + text).AppendLine();
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = role, FontWeight = FontWeight.Bold, Foreground = role == "WAITER" ? Brushes.LightSkyBlue : Brushes.LightGray });
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        _messages.Children.Add(panel); _scroll?.ScrollToEnd();
    });
    private async Task SendAsync()
    {
        if (_chat == null || _run != null || string.IsNullOrWhiteSpace(_prompt.Text)) return;
        var text = _prompt.Text; _prompt.Text = ""; AddMessage("You", text);
        _run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _send.IsEnabled = false; _stop.IsEnabled = true;
        try { await Task.Run(() => _chat.RunAsync(text, AddMessage, _run.Token)); }
        catch (OperationCanceledException) { AddMessage("WAITER", "Stopped. You can inspect the desktop or send another instruction."); }
        catch (Exception ex) { AddMessage("Error", ex.Message); }
        finally { _run.Dispose(); _run = null; _send.IsEnabled = true; _stop.IsEnabled = false; }
    }
    private async Task CloseSafelyAsync()
    {
        _run?.Cancel(); _lifetime.Cancel(); _send.IsEnabled = false;
        if (_vm != null) await _vm.DisposeAsync();
        _tools?.Session.Dispose(); _chat?.Dispose();
        _allowClose = true;
        Close();
    }
}
