using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace PersonaBot;

public sealed partial class MainWindow
{
    private const int CompanionPort = 38145;
    private const string DefaultCompanionDirectory = "https://personabot.uk/companion-directory/";
    private AndroidCompanionHost? _androidCompanion;
    private Window? _companionWindow;
    private CompanionRemoteSettings? _remoteSettings;
    private string _remoteMessage = Loc.Text("Remote access is off.");
    private event Action? CompanionRemoteStatusChanged;
    private string CompanionFolder => Path.Combine(Settings.Root, "AndroidCompanion");
    private string CompanionAddressFile => Path.Combine(CompanionFolder, "listen-address");
    private string CompanionRemoteFile => Path.Combine(CompanionFolder, "remote.json");

    private void RestoreAndroidCompanion()
    {
        try
        {
            if (File.Exists(CompanionAddressFile) && IPAddress.TryParse(File.ReadAllText(CompanionAddressFile), out var address))
            {
                var host = StartAndroidCompanion(address);
                if (File.Exists(CompanionRemoteFile))
                {
                    var saved = JsonSerializer.Deserialize<CompanionRemoteSettings>(File.ReadAllText(CompanionRemoteFile));
                    StartCompanionRemote(host, CompanionRemoteSettings.Parse(saved?.Url, saved?.Port, saved?.PublicAddress, saved?.UseUpnp ?? false));
                }
            }
        }
        catch (Exception ex) when (CompanionSetupError(ex))
        {
            Trace.TraceWarning($"Android companion could not restore its listener ({ex.GetType().Name}).");
            if (_androidCompanion != null) _remoteMessage = Loc.Text("Could not restore remote access. Check the directory settings.");
        }
    }

    private AndroidCompanionHost StartAndroidCompanion(IPAddress address) =>
        _androidCompanion = new AndroidCompanionHost(address, CompanionPort, CompanionFolder, new DpapiKeyStore(),
            (phone, token) => Dispatcher.UIThread.InvokeAsync(() => ApprovePhoneAsync(phone, token)),
            (request, token) => Dispatcher.UIThread.InvokeAsync(() => HandleCompanionAsync(request, token)));

    private async Task StopAndroidCompanionAsync(bool save)
    {
        if (save)
        {
            File.Delete(CompanionRemoteFile);
            File.Delete(CompanionAddressFile);
        }
        var host = _androidCompanion;
        _androidCompanion = null;
        _remoteSettings = null;
        _remoteMessage = Loc.Text("Remote access is off.");
        if (host != null) await host.DisposeAsync();
    }

    private void StartCompanionRemote(AndroidCompanionHost host, CompanionRemoteSettings settings)
    {
        host.StartRemote(settings, message => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_remoteSettings, settings)) return;
            _remoteMessage = message;
            CompanionRemoteStatusChanged?.Invoke();
        }));
        _remoteSettings = settings;
        _remoteMessage = Loc.Text("Updating the address directory…");
    }

    private void ShowAndroidCompanion()
    {
        if (_companionWindow is { } existing) { existing.Activate(); return; }
        var address = new TextBox { PlaceholderText = Loc.Text("PC’s private IPv4 address"), Text = _androidCompanion?.Endpoint.Split(':')[0] ?? SuggestedAddress() };
        var offer = new TextBox { IsVisible = false, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, PlaceholderText = Loc.Text("Pairing code") };
        var qr = new Image { Width = 232, Height = 232, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(qr, Loc.Text("Android pairing QR code"));
        var offerExpiry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        void ClearOffer()
        {
            offerExpiry.Stop();
            offer.Text = null;
            offer.IsVisible = false;
            qr.IsVisible = false;
            (qr.Source as Bitmap)?.Dispose();
            qr.Source = null;
        }
        offerExpiry.Tick += (_, _) => ClearOffer();
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var list = new StackPanel { Spacing = 7 };
        var toggle = UiKit.TextButton(Loc.Text("Enable phone access"));
        var pair = UiKit.TextButton(Loc.Text("Generate pairing code"), ButtonKind.Secondary);
        var directory = new TextBox { PlaceholderText = Loc.Text("HTTPS address directory URL"), Text = _remoteSettings?.Url ?? DefaultCompanionDirectory };
        var externalPort = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = _remoteSettings?.Port ?? CompanionPort, FormatString = "0" };
        var publicAddress = new TextBox { PlaceholderText = Loc.Text("Public IPv4 address (automatic if blank)"), Text = _remoteSettings?.PublicAddress };
        var upnp = new CheckBox { Content = Loc.Text("Ask my router to forward the port (UPnP)"), IsChecked = _remoteSettings?.UseUpnp ?? false };
        var routeHelp = new TextBlock { TextWrapping = TextWrapping.Wrap };
        void RefreshRouteHelp()
        {
            publicAddress.IsVisible = upnp.IsChecked != true;
            routeHelp.Text = upnp.IsChecked == true
                ? Loc.Text("PersonaBot requests a temporary TCP port mapping from your router while a phone is paired.")
                : Loc.Format("Forward the external TCP port to this PC’s phone listener on port {0}.", CompanionPort);
        }
        upnp.IsCheckedChanged += (_, _) => RefreshRouteHelp();
        RefreshRouteHelp();
        var remoteStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var remoteToggle = UiKit.TextButton(Loc.Text("Enable direct remote access"), ButtonKind.Secondary);
        var remoteSection = new Expander { Header = Loc.Text("Connect away from home"), IsExpanded = _remoteSettings != null, Content = new StackPanel
        {
            Spacing = 8, Children =
            {
                new TextBlock { Text = Loc.Text("Pair on Wi-Fi first. The directory shares your address with paired phones."), TextWrapping = TextWrapping.Wrap },
                directory, new TextBlock { Text = Loc.Text("External TCP port") }, externalPort, upnp, routeHelp, publicAddress, remoteToggle, remoteStatus
            }
        }};
        var window = new Window { Title = Loc.Text("Phone connection"), Width = 540, MaxHeight = 780, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        _companionWindow = window;
        AndroidCompanionHost? observed = null;
        void Changed() => Dispatcher.UIThread.Post(Refresh);
        void RefreshRemoteStatus() => remoteStatus.Text = _remoteMessage;

        void Refresh()
        {
            var host = _androidCompanion;
            if (!ReferenceEquals(host, observed))
            {
                if (observed != null) observed.PhonesChanged -= Changed;
                observed = host;
                if (observed != null) observed.PhonesChanged += Changed;
            }
            address.IsEnabled = host == null;
            pair.IsEnabled = host != null;
            remoteSection.IsVisible = host != null;
            remoteToggle.IsEnabled = host != null;
            directory.IsEnabled = externalPort.IsEnabled = publicAddress.IsEnabled = upnp.IsEnabled = _remoteSettings == null;
            UiKit.SetText(remoteToggle, _remoteSettings == null ? Loc.Text("Enable direct remote access") : Loc.Text("Disable direct remote access"));
            RefreshRemoteStatus();
            UiKit.SetText(toggle, host == null ? Loc.Text("Enable phone access") : Loc.Text("Disable phone access"));
            status.Text = host == null ? Loc.Text("Phone access is off. Enable it on your private network to pair.")
                : Loc.Format("Listening on {0}. Approve each new phone here.", host.Endpoint);
            list.Children.Clear();
            if (host == null) return;
            var phones = host.Phones();
            if (phones.Count == 0) list.Children.Add(new TextBlock { Text = Loc.Text("No phones paired.") });
            foreach (var phone in phones)
            {
                var revoke = UiKit.TextButton(Loc.Text("Revoke"), ButtonKind.Secondary, small: true);
                revoke.Click += (_, _) =>
                {
                    try { host.Revoke(phone.KeyHash); }
                    catch (Exception ex) when (CompanionSetupError(ex)) { status.Text = Loc.Text("Could not save the paired phone list."); }
                };
                var row = new DockPanel();
                DockPanel.SetDock(revoke, Dock.Right);
                row.Children.Add(revoke);
                row.Children.Add(new TextBlock { Text = phone.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
                list.Children.Add(row);
            }
        }

        toggle.Click += async (_, _) =>
        {
            toggle.IsEnabled = false;
            remoteSection.IsEnabled = false;
            try
            {
                if (_androidCompanion != null)
                {
                    await StopAndroidCompanionAsync(save: true);
                    ClearOffer();
                }
                else
                {
                    if (!IPAddress.TryParse(address.Text, out var parsed) || !ScreenPreviewProtocol.IsLocalAddress(parsed))
                        throw new ArgumentException(Loc.Text("Enter an IPv4 address from this PC’s private network."));
                    StartAndroidCompanion(parsed);
                    try { File.WriteAllText(CompanionAddressFile, parsed.ToString()); }
                    catch { await StopAndroidCompanionAsync(save: false); throw; }
                }
                Refresh();
            }
            catch (Exception ex) when (CompanionSetupError(ex))
            {
                Refresh();
                status.Text = ex is ArgumentException ? ex.Message : Loc.Text("Could not change phone access. Check the address and try again.");
            }
            finally { toggle.IsEnabled = true; remoteSection.IsEnabled = true; }
        };
        remoteToggle.Click += async (_, _) =>
        {
            if (_androidCompanion is not { } host) return;
            toggle.IsEnabled = remoteSection.IsEnabled = false;
            try
            {
                if (_remoteSettings != null)
                {
                    File.Delete(CompanionRemoteFile);
                    _remoteSettings = null;
                    _remoteMessage = Loc.Text("Disabling remote access…");
                    RefreshRemoteStatus();
                    await host.StopRemoteAsync();
                    _remoteMessage = Loc.Text("Remote access is off.");
                }
                else
                {
                    var settings = CompanionRemoteSettings.Parse(directory.Text, externalPort.Value, publicAddress.Text, upnp.IsChecked == true);
                    StartCompanionRemote(host, settings);
                    try { File.WriteAllText(CompanionRemoteFile, JsonSerializer.Serialize(settings)); }
                    catch
                    {
                        _remoteSettings = null;
                        await host.StopRemoteAsync();
                        throw;
                    }
                }
            }
            catch (Exception ex) when (CompanionSetupError(ex))
            {
                _remoteMessage = ex is ArgumentException ? ex.Message : Loc.Text("Could not change remote access.");
            }
            finally
            {
                toggle.IsEnabled = remoteSection.IsEnabled = true;
                Refresh();
            }
        };
        pair.Click += (_, _) =>
        {
            if (_androidCompanion is not { } host) return;
            ClearOffer();
            var code = host.Offer();
            qr.Source = PairingQrBitmap(code);
            qr.IsVisible = true;
            offer.Text = code;
            offer.IsVisible = true;
            offerExpiry.Start();
            status.Text = Loc.Text("Scan the QR code or enter the pairing code on your phone, then approve it here. The code expires in two minutes.");
        };
        window.Content = new ScrollViewer { Content = new StackPanel { Margin = new Thickness(20), Spacing = 10, Children =
        {
            new TextBlock { Text = Loc.Text("Android companion"), FontSize = 22, FontWeight = FontWeight.SemiBold },
            status, address, toggle, pair, qr, offer, list, remoteSection
        }}};
        CompanionRemoteStatusChanged += RefreshRemoteStatus;
        window.Closed += (_, _) =>
        {
            if (observed != null) observed.PhonesChanged -= Changed;
            CompanionRemoteStatusChanged -= RefreshRemoteStatus;
            ClearOffer();
            _companionWindow = null;
        };
        Refresh();
        window.Show(this);
    }

    private static Bitmap PairingQrBitmap(string code)
    {
        const int size = 232;
        var cells = CompanionPairingQr.Encode(code, size);
        using var raster = new SkiaSharp.SKBitmap(size, size);
        raster.Erase(SkiaSharp.SKColors.White);
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                if (cells[x, y]) raster.SetPixel(x, y, SkiaSharp.SKColors.Black);
        using var png = raster.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        using var stream = png.AsStream();
        return new Bitmap(stream);
    }

    private async Task<bool> ApprovePhoneAsync(string phone, CancellationToken token)
    {
        if (token.IsCancellationRequested || _view.IsClosing) return false;
        var approve = UiKit.TextButton(Loc.Text("Approve phone"));
        var reject = UiKit.TextButton(Loc.Text("Reject"), ButtonKind.Secondary);
        var dialog = new Window { Title = Loc.Text("Approve Android phone"), Width = 410, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 12, Children =
                {
                    new TextBlock { Text = Loc.Format("Allow {0} to view PersonaBot chats and VM screens and send or stop work?", phone), TextWrapping = TextWrapping.Wrap },
                    approve, reject
                }
            }};
        approve.Click += (_, _) => dialog.Close(true);
        reject.Click += (_, _) => dialog.Close(false);
        var pending = dialog.ShowDialog<bool>(_companionWindow ?? this);
        using var stop = token.Register(() => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(false); }));
        return await pending;
    }

    private async Task<AndroidCompanionHost.Response> HandleCompanionAsync(CompanionRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_view.IsClosing) return new(new(Error: Loc.Text("PersonaBot is closing.")));
        if (request.Action == "calendar")
        {
            var calendar = _view.ActiveView is { } active
                ? await active.ReadCompanionCalendarAsync(request.CalendarWeek, request.CalendarOffset, token)
                : new CompanionReply(Error: Loc.Text("The calendar opens once PersonaBot has started."));
            return new(calendar with { SupportsCalendar = true });
        }
        if (request.Action == "calendar-run-now")
            return new(_view.ActiveView is { } calendarView
                ? await calendarView.RunCalendarBookingNowAsync(request.BookingId, token)
                : new CompanionReply(Error: Loc.Text("The calendar opens once PersonaBot has started.")));
        var views = _view.CompanionViews();
        if (request.Action is "activity-log" or "calendar-runs")
        {
            var history = request.Action == "calendar-runs";
            try
            {
                var page = await Task.Run(() => history
                    ? ActivityLog.ReadBookingRuns(request.BookingId, request.CalendarOffset)
                    : ActivityLog.Read(request.ActivityLogQuery ?? new()), token);
                token.ThrowIfCancellationRequested();
                var machines = page.Items.Where(item => item.ChatAvailable)
                    .Select(item => (item.PersonaId, item.ProjectId)).Distinct()
                    .ToDictionary(scope => scope, scope => views.Select(view => view.ActivityMachineId(scope.PersonaId, scope.ProjectId))
                        .FirstOrDefault(machine => machine != null));
                var items = page.Items.Select(item => item with
                {
                    StartedAt = history ? item.StartedAt.ToLocalTime() : item.StartedAt,
                    Chat = item.ChatAvailable && item.ChatId is { } chat && machines.GetValueOrDefault((item.PersonaId, item.ProjectId)) is { } machine
                        ? new CompanionChatKey(machine, item.PersonaId, chat) : null
                }).ToArray();
                return new(new(ActivityLog: page with { Items = items }, SupportsActivityLog: true));
            }
            catch (ArgumentException ex)
            {
                return new(new(Error: ex.Message, SupportsActivityLog: true));
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
            {
                Trace.TraceWarning($"Companion activity log could not be read: {ex.Message}");
                return new(new(Error: history ? Loc.Text("Could not load run history.") : Loc.Text("Could not load activity."), SupportsActivityLog: true));
            }
        }
        if (request.Action == "overview")
            return new(new(Pc: Environment.MachineName, Chats: views.SelectMany(view => view.CompanionChats()).Take(500).ToArray(),
                Machines: views.Select(view => view.CompanionMachineInfo()).OfType<CompanionMachine>().ToArray(),
                Bots: views.Where(view => view.CurrentMachine != null).SelectMany(view => view.AllPersonas)
                    .DistinctBy(persona => persona.Id)
                    .Select(persona => new CompanionBot(persona.Id, persona.Name, persona.Avatar, persona.Colour, persona.Tagline)).ToArray(),
                SupportsNewChat: true, SupportsScreenControl: true, SupportsChatCommands: true, SupportsHelper: true));
        var machineId = request.Chat?.MachineId ?? request.MachineId;
        var target = views.FirstOrDefault(view => view.CurrentMachine?.Id == machineId && machineId != null);
        if (target == null) return new(new(Error: Loc.Text("Open this VM on the PC first.")));
        switch (request.Action)
        {
            case "helper-look":
                return new(await target.SuggestCompanionHelpAsync(request.Chat, request.Value == "requested", token));
            case "guide-start" when request.Text is { Length: > 0 and <= 2_000 } question:
                return new(await target.StartCompanionGuideAsync(request.Chat, question, token));
            case "guide-state" or "guide-reply" or "guide-end" when request.GuideSession is { } guide:
                return new(target.UpdateCompanionGuide(guide, request));
            case "take-control":
                return new(new(), Control: target.TakeCompanionControl(request.Chat));
            case "new-chat" when request.PersonaId is { Length: > 0 and <= 128 } personaId &&
                    request.MessageId is { } requestId && requestId != Guid.Empty:
                return new(new(CreatedChat: target.CreateCompanionChat(machineId!, personaId, requestId)));
            case "history" when request.Chat is { } chat:
                return new(target.CompanionHistory(chat, request.Before));
            case "chat-details" when request.Chat is { } chat:
                return new(new(Chats: [target.ReadCompanionChat(chat)]));
            case "recording-list" when request.Chat is { } chat:
                return new(await target.CompanionRecordingsAsync(chat, request.RecordingStartedAt, request.RecordingId, token));
            case "recording-search" when request.Chat is { } chat && request.RecordingQuery is { } query:
                return new(await target.SearchCompanionRecordingsAsync(chat, query, request.RecordingId, token));
            case "recording-timeline" or "recording-frames" when request.Chat is { } chat &&
                    request.RecordingId is { Length: > 0 and <= 128 } id && !string.IsNullOrWhiteSpace(id):
                return new(await target.CompanionRecordingAsync(chat, id,
                    request.Action == "recording-frames" ? request.RecordingOffset : null, token, request.ImagePosition));
            case "recording-delete" or "recording-folder" when request.Chat is { } chat &&
                    request.RecordingId is { Length: > 0 and <= 128 } id && !string.IsNullOrWhiteSpace(id):
                return new(await target.ManageCompanionRecordingAsync(chat, id, request.Action == "recording-delete", token));
            case "recording-review-start" or "recording-review-status" or "recording-review-cancel" when request.Chat is { } chat:
                return new(target.CompanionReview(chat, request.Action));
            case "recording-edit" when request.Chat is { } chat && request.RecordingEdit is { } edit &&
                    request.RecordingId is { Length: > 0 and <= 128 } id && !string.IsNullOrWhiteSpace(id):
                return new(await target.SaveCompanionRecordingAsync(chat, id, edit, token));
            case "spoken-reply" when request.Chat is { } chat && request.MessageTime is { } time:
                return new(await target.CompanionSpokenReplyAsync(chat, time, token));
            case "chat-command" when request.Chat is { } chat && request.Text is { Length: > 0 and <= 4_000 } command &&
                    request.MessageId is { } commandId && commandId != Guid.Empty:
                return new(await target.RunCompanionCommandAsync(chat, command, request.GoalId, commandId, token));
            case "chat-preferences" when request.Chat is { } chat:
                return new(target.CompanionPreferences(chat, request.Text, request.Value));
            case "rename-chat" or "pin-chat" or "move-chat" or "delete-chat" when request.Chat is { } chat:
                return new(await target.ManageCompanionChatAsync(chat, request.Action, request.Value, token));
            case "cancel-queued" when request.Chat is { } chat && request.QueueId is { Length: > 0 and <= 128 } id:
                return new(target.CancelCompanionQueueItem(chat, id));
            case "immediate-queued" when request.Chat is { } chat && request.QueueId is { Length: > 0 and <= 128 } id:
                return new(await target.MakeCompanionQueueItemImmediateAsync(chat, id, token));
            case "message-image" when request.Chat is { } chat && request.ImagePosition is >= 0 and var position &&
                    request.MessageTime is { } time:
                return target.CompanionMessageImage(chat, position, time) is { } image
                    ? new(new(MessageImage: image)) : new(new(Error: Loc.Text("This image is no longer available.")));
            case "send" when request.Chat is { } chat && request.Text is { Length: > 0 and <= 4000 } text &&
                    !string.IsNullOrWhiteSpace(text) && request.MessageId is { } messageId && messageId != Guid.Empty:
                await target.SendFromCompanionAsync(chat, text.Trim(), messageId, token, request.Upload, request.FromVoice);
                return new(new());
            case "stop" when request.Chat is { } chat:
                target.StopFromCompanion(chat);
                return new(new());
            case "screen":
                return target.CompanionScreen(request.Chat) is { } screen
                    ? new(new(ScreenIdentity: target.CompanionScreenOwner(screen, request.Chat)), screen,
                        Pointer: request.Value == CompanionPointer.Mode ? () => target.ReadCompanionPointer(screen) : null)
                    : new(new(Error: Loc.Text("This display is not available. Start the VM or open the chat’s desktop on the PC.")));
            default:
                return new(new(Error: Loc.Text("Invalid companion request.")));
        }
    }

    private static string SuggestedAddress() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                adapter.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)
            .OrderByDescending(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(item => item.Address)
            .FirstOrDefault(address => ScreenPreviewProtocol.IsLocalAddress(address) && !IPAddress.IsLoopback(address))?.ToString()
            ?? IPAddress.Loopback.ToString();

    private static bool CompanionSetupError(Exception ex) =>
        ex is IOException or SocketException or ArgumentException or UnauthorizedAccessException or InvalidOperationException or
            System.Security.Cryptography.CryptographicException or JsonException;
}
