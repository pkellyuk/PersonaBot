using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private Window? _chatWindow;
    private Button? _popChat;
    private Grid? _detachedChatHost;
    private Size _detachedChatSize = new(620, 700);

    private Window? ChatMainWindow => TopLevel.GetTopLevel(this) as Window
        ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    private Button BuildPopChatButton()
    {
        var button = new Button();
        button.Click += (_, _) =>
        {
            var window = _chatWindow;
            // Avalonia's gesture handlers still use the original visuals after Button.Click.
            Dispatcher.UIThread.Post(() =>
            {
                if (_closing || _chatWindow != window) return;
                if (ChatMainWindow is not { } mainWindow) return;
                if (window == null) PopChatOut(mainWindow, activate: true);
                else
                {
                    var mainWasHidden = !mainWindow.IsVisible;
                    window.Close();
                    if (mainWasHidden) FocusMainChat(mainWindow);
                }
            }, DispatcherPriority.Background);
        };
        _popChat = button;
        UpdatePopChatButton();
        return button;
    }

    private void UpdatePopChatButton()
    {
        if (_popChat == null) return;
        var label = _chatWindow == null ? Loc.Text("Pop chat out") : Loc.Text("Pop chat back in");
        UiKit.Look(_popChat, _chatWindow == null ? UiIcons.PopOut : UiIcons.PopIn, label, iconOnly: true);
        AutomationProperties.SetName(_popChat, label);
    }

    public void OpenMiniChat()
    {
        if (_closing || ChatMainWindow is not { } mainWindow) return;
        if (_chatWindow is { } window)
        {
            ActivateChatWindow(window);
            _prompt.Focus();
        }
        else
        {
            PopChatOut(mainWindow, activate: true);
        }
    }

    private void PopChatOut(Window mainWindow, bool activate)
    {
        if (_closing || _chatWindow != null || _chatCard is not { } card) return;
        var fromTray = !mainWindow.IsVisible;
        var size = fromTray ? new Size(520, 560) : _detachedChatSize;
        var window = new Window
        {
            Width = size.Width,
            Height = size.Height,
            MinWidth = 420,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = Brush("#121A2B"),
            Foreground = Foreground,
            Icon = mainWindow.Icon,
            ShowActivated = activate,
            Topmost = !activate,
            RequestedThemeVariant = mainWindow.ActualThemeVariant
        };
        foreach (var (key, value) in Resources)
            window.Resources[key] = value;
        var host = new Grid();
        window.Content = host;
        _chatWindow = window;
        _detachedChatHost = host;
        window.PropertyChanged += (_, change) =>
        {
            if (change.Property == Window.WindowStateProperty && window.WindowState == WindowState.Minimized)
                HideMiniBrowser();
        };
        window.Closed += (_, _) =>
        {
            HideMiniBrowser();
            if (_modalHost == host) CloseModal();
            host.Children.Remove(card);
            if (!fromTray && window.WindowState == WindowState.Normal && window.ClientSize.Width > 0 && window.ClientSize.Height > 0)
                _detachedChatSize = window.ClientSize;
            _chatWindow = null;
            _detachedChatHost = null;
            UpdatePopChatButton();
            if (_closing) return;
            ApplyChatLayout();
            if (mainWindow.IsVisible) FocusMainChat(mainWindow);
        };

        ApplyChatLayout();
        // Drain layout work for the removed card before it joins the other window.
        mainWindow.UpdateLayout();
        host.Children.Add(card);
        AttachMiniBrowser(host);
        UpdatePopChatButton();
        // Show a separate taskbar window which can stay open when the main window is minimised.
        window.Show();
        if (activate) Dispatcher.UIThread.Post(() => _prompt.Focus(), DispatcherPriority.Loaded);
    }

    private void FocusMainChat(Window mainWindow)
    {
        if (!_displayActive && _machine is { } machine) OpenMachineInTab?.Invoke(machine);
        ActivateChatWindow(mainWindow);
        if (!ChatMinimised) _prompt.Focus();
    }

    private static void ActivateChatWindow(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (!window.IsVisible) window.Show();
        window.Activate();
    }
}
