namespace PersonaBot.Mac;

public sealed partial class MacQemuRuntime
{
    private readonly List<int> _botPorts = [];
    private readonly Dictionary<int, BotDisplayScreen> _botDisplays = [];
    private readonly SemaphoreSlim _botDisplayGate = new(1);
    private bool _botDisplayPackagesReady;
    private const string BotDesktop = "icewm";

    public IBotScreen? FindBotDisplay(GuestAccount account)
    {
        lock (_botDisplays)
            return _botDisplays.Values.FirstOrDefault(screen =>
                screen.Account.User == account.User && screen.Account.ChatId == account.ChatId);
    }

    public async Task<IBotScreen> OpenBotDisplayAsync(GuestAccount account, Action<string> status, CancellationToken token)
    {
        await _botDisplayGate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (FindBotDisplay(account) is { } open) return open;
            if (_botPorts.Count == 0) throw new InvalidOperationException("Start the VM before opening a chat screen.");
            int number;
            lock (_botDisplays)
                number = Enumerable.Range(1, _botPorts.Count).FirstOrDefault(n => !_botDisplays.ContainsKey(n));
            if (number == 0) throw new InvalidOperationException("All chat screens on this VM are in use.");

            if (!_botDisplayPackagesReady)
            {
                status(Loc.Text("Preparing the packages for chat screens…"));
                await RunDisplayCommandAsync($"""
                    install -d -m 755 {BotDisplays.LogFolder}
                    if ! (command -v Xvnc && command -v xauth && command -v dbus-launch) >/dev/null &&
                       ! systemctl is-active --quiet personabot-chat-packages.service; then
                        systemctl reset-failed personabot-chat-packages.service 2>/dev/null || :
                        systemd-run --unit=personabot-chat-packages --collect /bin/sh -c '
                            export DEBIAN_FRONTEND=noninteractive
                            if apt-get update && apt-get install -y --no-install-recommends {BotDisplays.Packages}; then
                                echo {BotDisplays.InstalledMarker}
                            else
                                echo {BotDisplays.FailedMarker}
                            fi
                        ' >/dev/null
                    fi
                    """, token);
                using var install = CancellationTokenSource.CreateLinkedTokenSource(token);
                install.CancelAfter(TimeSpan.FromMinutes(15));
                while (true)
                {
                    var progress = await Shell.ExecuteAsync($"""
                        if command -v Xvnc >/dev/null && command -v xauth >/dev/null && command -v dbus-launch >/dev/null &&
                            ! systemctl is-active --quiet personabot-chat-packages.service; then
                            echo {BotDisplays.InstalledMarker}
                        else
                            journalctl --no-pager -b -u personabot-chat-packages.service -o cat -n 6
                        fi
                        """, install.Token);
                    var lines = progress.Split('\n', StringSplitOptions.TrimEntries);
                    if (lines.Contains(BotDisplays.FailedMarker, StringComparer.Ordinal))
                        throw new IOException(Loc.Format("Chat screen packages could not be installed: {0}", progress.Trim()));
                    if (lines.Contains(BotDisplays.InstalledMarker, StringComparer.Ordinal)) break;
                    await Task.Delay(TimeSpan.FromSeconds(2), install.Token);
                }
                _botDisplayPackagesReady = true;
            }

            await RunDisplayCommandAsync("set -e\n" + GuestAccount.InstallHelpersScript + "\n" + BotDisplays.LauncherScript, token);
            await new AccountShell(Shell, account).ExecuteAsync("true", token);
            var size = new GuestResolution(ScreenBounds.Width, ScreenBounds.Height);
            async Task Start(CancellationToken cancellation)
            {
                var output = await RunDisplayCommandAsync(BotDisplays.StartScript(account, number, size, BotDesktop), cancellation);
                if (!output.Contains(BotDisplays.ReadyMarker, StringComparison.Ordinal) ||
                    output.Contains(BotDisplays.FailedMarker, StringComparison.Ordinal))
                    throw new IOException(Loc.Format("The chat screen did not start: {0}", output.Trim()));
            }
            status(Loc.Format("Starting {0}'s chat screen…", account.DisplayName));
            try
            {
                await Start(token);
            }
            catch
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                try { await Shell.ExecuteAsync(BotDisplays.StopScript(account, number), cleanup.Token); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                { MacLog.Write($"Chat screen startup cleanup failed: {ex.Message}"); }
                throw;
            }
            var screen = new BotDisplayScreen(account, number, _botPorts[number - 1], size) { Revive = Start };
            lock (_botDisplays) _botDisplays.Add(number, screen);
            return screen;
        }
        finally { _botDisplayGate.Release(); }
    }

    public async Task CloseBotDisplayAsync(GuestAccount account, CancellationToken token)
    {
        await _botDisplayGate.WaitAsync(token);
        try
        {
            if (FindBotDisplay(account) is not BotDisplayScreen screen) return;
            await RunDisplayCommandAsync(BotDisplays.StopScript(screen.Account, screen.DisplayNumber), token);
            lock (_botDisplays) _botDisplays.Remove(screen.DisplayNumber);
            await screen.DisposeAsync();
        }
        finally { _botDisplayGate.Release(); }
    }

    private async Task<string> RunDisplayCommandAsync(string script, CancellationToken token)
    {
        var output = await Shell.ExecuteAsync(script, token);
        if (!output.TrimEnd().EndsWith("Exit code: 0", StringComparison.Ordinal))
            throw new IOException(output.Trim());
        return output;
    }

    private async Task DisposeBotDisplaysAsync()
    {
        await _botDisplayGate.WaitAsync();
        try
        {
            BotDisplayScreen[] screens;
            lock (_botDisplays)
            {
                screens = _botDisplays.Values.ToArray();
                _botDisplays.Clear();
            }
            foreach (var screen in screens) await screen.DisposeAsync();
        }
        finally { _botDisplayGate.Release(); }
    }
}
