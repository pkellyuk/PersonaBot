using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Waiter;

public sealed partial class MainWindow : Window
{
    private readonly bool _preview;
    private Settings _settings = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _run;
    private QemuRuntime? _vm;
    private GuestComputer? _computer;
    private GuestComputer? _humanComputer;
    private GuestTools? _tools;
    private TestingChat? _chat;
    private readonly TextBlock _status = new() { Text = "Let's set up your testing computer", Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _error = new() { Foreground = Brushes.Salmon, TextWrapping = TextWrapping.Wrap };
    private readonly DesktopSurface _screen = new();
    private readonly StackPanel _messages = new() { Spacing = 8, Margin = new Thickness(12) };
    private readonly TextBox _prompt = new() { PlaceholderText = "Message WAITER…", AcceptsReturn = true, MinHeight = 86, MaxHeight = 180, TextWrapping = TextWrapping.Wrap, Background = Brush("#0F172A"), BorderThickness = new Thickness(0), Padding = new Thickness(12), FontSize = 14 };
    private readonly Button _send = new() { Content = "Send ↑", IsEnabled = false, Background = Brush("#2C5EE8"), Foreground = Brushes.White };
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
    private readonly NumericUpDown _turnLimit = new() { Minimum = 1, Maximum = 10000, Increment = 50 };

    public MainWindow(bool preview = false)
    {
        _preview = preview;
        Title = "WAITER · Windows AI Tester";
        Width = 1440; Height = 940; MinWidth = 1000; MinHeight = 650;
        Background = Brush("#0B1020");
        Foreground = Brush("#F3F7FF");
        Resources["BgPrimaryBrush"] = Background;
        Resources["BorderPrimaryBrush"] = Brush("#2A3853");
        Resources["AccentPrimaryBrush"] = Brush("#4F8CFF");
        try { _settings = Settings.Load(); }
        catch (Exception ex) { _error.Text = "Settings could not be read: " + ex.Message; }
        if (preview) _settings = new Settings { Model = "preview-unused", SetupComplete = true };
        _url.Text = _settings.BaseUrl; _model.Text = _settings.Model; _qemu.Text = _settings.QemuPath;
        _cpus.Value = _settings.CpuCount; _ram.Value = _settings.MemoryMb; _disk.Value = _settings.DiskGb;
        _turnLimit.Value = _settings.MaxModelTurns;
        _provider.SelectedIndex = _settings.ProviderType == "openai-responses" ? 1 : 0;
        _send.Click += async (_, _) => await SendAsync();
        _stop.Click += (_, _) => { _run?.Cancel(); };
        Opened += async (_, _) =>
        {
            if (_settings.SetupComplete) { ShowWorkspace(); _bootTask = BootAsync(); await _bootTask; }
            else ShowWizard();
        };
        Closing += (_, args) =>
        {
            if (_allowClose) return;
            args.Cancel = true;
            if (!_closing) { _closing = true; _ = CloseSafelyAsync(); }
        };
    }
    private static SolidColorBrush Brush(string color) => new(Color.Parse(color));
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
            form.Children.Add(Label("Model turns per instruction")); form.Children.Add(_turnLimit);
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
                    _settings.MaxModelTurns = (int)(_turnLimit.Value ?? 300);
                    _settings.BaseUrl = _url.Text?.Trim() ?? ""; _settings.Model = _model.Text?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(_apiKey.Text)) _settings.ApiKey = _apiKey.Text;
                    _settings.QemuPath = _qemu.Text?.Trim() ?? "";
                    _settings.CpuCount = (int)(_cpus.Value ?? 2); _settings.MemoryMb = (int)(_ram.Value ?? 4096); _settings.DiskGb = (int)(_disk.Value ?? 10);
                    _settings.Validate(); _settings.Save();
                    Content = null; ShowWorkspace(); _bootTask = BootAsync(); await _bootTask;
                }
                catch (Exception ex) { _error.Text = ex.Message; }
            }));
            form.Children.Add(buttons);
        }
        form.Children.Add(_error);
        Content = new ScrollViewer { Content = form, Padding = new Thickness(30) };
    }
    private void SetStatus(string text) => Dispatcher.UIThread.Post(() => _status.Text = text);
    private async Task BootAsync()
    {
        _booting = true;
        try
        {
            _settings.Validate();
            if (!_preview) _savedSession = SessionStore.Load();
            _frozen = false; _pauseReady = false;
            await VmImage.PrepareAsync(_settings, SetStatus, _lifetime.Token);
            _vm = new QemuRuntime(Settings.VmDirectory);
            _vm.DisplayReady += () => _ = RefreshScreenAsync();
            SetStatus("Booting your Linux testing computer…");
            await _vm.StartAsync(_settings, _lifetime.Token, _savedSession);
            await GuestDesktop.EnsureAsync(_vm.Shell, SetStatus, _lifetime.Token);
            if (!_vm.Restored) await GuestBrowser.EnsureAsync(_vm.Shell, SetStatus, _lifetime.Token);
            _computer = new GuestComputer(_vm); _humanComputer = new GuestComputer(_vm); _tools = new GuestTools(_computer, _vm.Shell);
            _computer.PointerMoved += point => Dispatcher.UIThread.Post(() => { if (!_frozen) _screen.SetAiPointer(point); });
            _computer.PointerClicked += point => Dispatcher.UIThread.Post(() => _screen.ShowClick(point, ai: true));
            _humanComputer.PointerClicked += point => Dispatcher.UIThread.Post(() => _screen.ShowClick(point, ai: false));
            _chat = new TestingChat(_settings, _tools);
            await RestoreSessionAsync();
            _transcriptRestored = true;
            _pause.IsEnabled = _freeze.IsEnabled = true;
            _settings.SetupComplete = true;
            if (!_preview) _settings.Save();
            _send.IsEnabled = !_preview; SetStatus("Ready · Linux guest only · " + _settings.CpuCount + " CPUs · 1280 × 800" + (_preview ? " · Preview (AI disabled)" : ""));
            AddMessage("WAITER", _preview ? "Desktop preview: no provider calls are made. Close and reopen normally to configure your AI provider." : _savedSession != null ? "Your desktop and chat are restored. Send a message when you're ready to continue." : "Let's go. Which website are we testing, and which journeys matter most?");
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
        var vm = _vm;
        if (vm == null) return;
        try
        {
            while (!_lifetime.IsCancellationRequested && ReferenceEquals(_vm, vm))
            {
                if (!_frozen)
                {
                    var bytes = await vm.CaptureAsync(_lifetime.Token);
                    await Dispatcher.UIThread.InvokeAsync(() => { if (!_frozen && ReferenceEquals(_vm, vm)) _screen.SetFrame(bytes); });
                }
                await Task.Delay(500, _lifetime.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (ReferenceEquals(_vm, vm)) SetStatus("Desktop feed stopped: " + ex.Message); }
    }
    private async Task CloseSafelyAsync()
    {
        IsEnabled = false; _hoverTimer.Stop();
        try
        {
            if (_booting) { _lifetime.Cancel(); if (_bootTask != null) await _bootTask; }
            else await SaveSessionAsync();
        }
        catch (Exception ex)
        {
            _closing = false; IsEnabled = true; _hoverTimer.Start();
            _status.Text = "Session could not be saved: " + ex.Message + ". The window stayed open; close again to retry.";
            return;
        }
        _run?.Cancel(); _lifetime.Cancel(); _send.IsEnabled = false;
        if (_vm != null) await _vm.DisposeAsync();
        _tools?.Session.Dispose(); _chat?.Dispose();
        _screen.Dispose();
        _allowClose = true;
        Close();
    }
}
