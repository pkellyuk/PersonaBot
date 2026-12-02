using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private static readonly TimeSpan ChatAlertDuration = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ChatAlertCooldown = TimeSpan.FromSeconds(15);
    private static readonly ConditionalWeakTable<TopLevel, WindowNotificationManager> ChatNotifications = new();
    // One audible alert at a time across all computer tabs.
    private static long? _lastChatAlert;

    private sealed record ChatAlert(ChatRun Run, string Reason);

    private ChatAlert? _chatAlert;
    private bool _chatAlertBright;
    private Border? _chatAlertFrame;
    private TextBlock? _chatAlertReason;

    private async Task<ChatAlertResult> AlertChatAsync(string chatId, string reason, CancellationToken token) =>
        await Dispatcher.UIThread.InvokeAsync(() => ShowChatAlert(chatId, reason), DispatcherPriority.Normal, token);

    private ChatAlertResult ShowChatAlert(string chatId, string reason)
    {
        if (_closing || _chatAlertFrame == null || LiveChatRuns().FirstOrDefault(run => run.ChatId == chatId) is not { } run)
            return ChatAlertResult.Unavailable;

        if (_settings.DoNotDisturb) return ChatAlertResult.DoNotDisturb;
        if (ChatMainWindow is not { } mainWindow) return ChatAlertResult.Unavailable;
        var now = Stopwatch.GetTimestamp();
        if (_lastChatAlert is { } last && Stopwatch.GetElapsedTime(last, now) < ChatAlertCooldown)
            return ChatAlertResult.Throttled;

        _lastChatAlert = now;
        var trayPopup = _platform.SupportsSystemTray && _settings.KeepRunningInTray && !mainWindow.IsVisible
            ? ShowTrayChat(mainWindow) : null;
        var chatWindow = _chatWindow ?? mainWindow;
        var alert = new ChatAlert(run, reason);
        _chatAlert = alert;
        _chatAlertBright = true;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(_chatAlert, alert))
            {
                timer.Stop();
                return;
            }
            if (Stopwatch.GetElapsedTime(now) >= ChatAlertDuration || _closing)
            {
                timer.Stop();
                _chatAlert = null;
                if (trayPopup != null && trayPopup == _chatWindow) trayPopup.Topmost = false;
            }
            _chatAlertBright = !_chatAlertBright;
            UpdateChatAlert();
        };
        UpdateChatAlert();
        timer.Start();

        // Keep the current chat and focus when the alert comes from another conversation.
        if (!ShowsAlertChat(run) || !chatWindow.IsVisible || chatWindow.WindowState == WindowState.Minimized)
        {
            var host = _chatWindow is { IsVisible: true, WindowState: not WindowState.Minimized } ? _chatWindow : mainWindow;
            var notifications = ChatNotifications.GetValue(host, window => new WindowNotificationManager(window));
            notifications.Show(new Notification(
                Loc.Format("{0} needs your attention", run.Persona.Name), reason, expiration: TimeSpan.FromSeconds(12),
                onClick: () => _ = OpenAlertChatAsync(run, mainWindow)));
        }
        if (!SoundMuted && SoundVolume > 0) _ = ChatAlertChime.PlayAsync(SoundVolume);
        return ChatAlertResult.Shown;
    }

    private Window? ShowTrayChat(Window mainWindow)
    {
        if (_chatWindow == null) PopChatOut(mainWindow, activate: false);
        else if (_chatWindow.WindowState == WindowState.Minimized)
        {
            // Show it again without activating. Restoring an already visible window can activate it.
            _chatWindow.Hide();
            _chatWindow.ShowActivated = false;
            _chatWindow.WindowState = WindowState.Normal;
            _chatWindow.Show();
        }
        if (_chatWindow != null) _chatWindow.Topmost = true;
        return _chatWindow;
    }

    private bool ShowsAlertChat(ChatRun run) =>
        (_chatWindow != null || (_displayActive && !ChatMinimised)) &&
        _chatStore?.ProjectId == run.Store.ProjectId && _chatStore.ActiveId == run.ChatId;

    private void UpdateChatAlert()
    {
        if (_chatAlertFrame == null || _chatAlertReason == null) return;
        var show = _chatAlert is { } alert && ShowsAlertChat(alert.Run);
        _chatAlertFrame.IsVisible = show;
        _chatAlertFrame.Opacity = _chatAlertBright ? 1 : 0.2;
        _chatAlertReason.Text = show ? _chatAlert?.Reason : null;
        _chatAlertReason.IsVisible = show;
        UpdateChatRunIndicators();
    }

    private async Task OpenAlertChatAsync(ChatRun run, Window mainWindow)
    {
        if (_closing) return;
        if (!_displayActive && _machine is { } machine) OpenMachineInTab?.Invoke(machine);
        await OpenBotChatAsync(run.Persona, run.ChatId);
        if (ChatMinimised) SetChatMinimised(false);
        ActivateChatWindow(_chatWindow ?? mainWindow);
    }
}
