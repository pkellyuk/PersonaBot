using System;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Linq;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia.Threading;
using Automaton.Core.Services;
using Automaton.Core.Services.WebUi;
using Automaton.UI.Models;
using Automaton.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Automaton.UI.Surfaces;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.ViewModels;

/// <summary>
/// <see cref="IWebUiChatBridge"/> - the master's chat as browsers on the WebUI
/// see it.
/// </summary>
/// <remarks>
/// <para>
/// This mirrors the active <see cref="ChatSessionState"/> the same way the
/// in-window embed does, and for the same reason: the live
/// <see cref="ChatSurfaceEventBus"/> only fires for local generation, so a
/// browser driven by it would show nothing during a remote conversation.
/// </para>
/// <para>
/// It is deliberately kept separate from the embed's wiring rather than sharing
/// it. The embed is created and torn down with the <c>ShowWebChat</c> toggle and
/// on navigation; browser sessions outlive both, and coupling them would let a
/// desktop toggle blank out someone else's browser. Only the payload builder
/// (<see cref="WebChatTranscript"/>) is shared, which is what keeps the two
/// surfaces showing the same thing.
/// </para>
/// </remarks>
public partial class MainWindowViewModel : IWebUiChatBridge
{
    /// <summary>Coalesces streaming deltas into one push per interval.</summary>
    private static readonly TimeSpan WebUiResyncInterval = TimeSpan.FromMilliseconds(150);

    private readonly object _webUiSessionLock = new();
    private ChatSessionState? _webUiSession;
    private DispatcherTimer? _webUiResyncTimer;
    private bool _webUiWired;

    /// <inheritdoc />
    public event EventHandler? TranscriptChanged;

    /// <summary>
    /// Starts mirroring for the WebUI. Called once the master decides to serve
    /// browsers; until then nothing is subscribed and this costs nothing.
    /// </summary>
    public void StartWebUiMirror()
    {
        if (_webUiWired)
        {
            return;
        }

        _webUiWired = true;
        RebindWebUiSession();
        StartWebUiTreeWatch();
        StartWebUiModelWatch();
        StartWebUiStatusWatch();
        StartWebUiAttachmentWatch();
        StartWebUiEffortWatch();
        StartWebUiPermissionWatch();
        StartWebUiQuestionWatch();
        AutomatonDebug.Log("[WebUi] chat mirror started");
    }

    /// <summary>
    /// Points the mirror at whatever session is now current. Invoked from the
    /// session-switch sites so a browser follows the desktop rather than pinning
    /// itself to the conversation that happened to be open when it connected.
    /// </summary>
    internal void NotifyWebUiSessionChanged()
    {
        if (!_webUiWired)
        {
            return;
        }

        RebindWebUiSession();
        RaiseWebUiTranscriptChanged();

        // The selected node moved, so every browser's highlight is now stale.
        RaiseWebUiTreeChanged();

        // A different chat has a different model list and override.
        RaiseWebUiModelsChanged();

        // ...and its own thinking effort.
        RaiseWebUiEffortChanged();

        // A question belongs to whichever chat raised it, so a browser that
        // follows the desktop somewhere else must stop showing the old one.
        RaiseWebUiQuestionChanged();
    }

    private void RebindWebUiSession()
    {
        lock (_webUiSessionLock)
        {
            var next = _currentChatSession;
            if (ReferenceEquals(next, _webUiSession))
            {
                return;
            }

            UnsubscribeWebUiSession(_webUiSession);
            _webUiSession = next;
            SubscribeWebUiSession(next);
        }
    }

    private void SubscribeWebUiSession(ChatSessionState? session)
    {
        if (session is null)
        {
            return;
        }

        session.Messages.CollectionChanged += OnWebUiMessagesChanged;
        foreach (ChatMessage message in session.Messages)
        {
            message.PropertyChanged -= OnWebUiMessagePropertyChanged;
            message.PropertyChanged += OnWebUiMessagePropertyChanged;
        }
    }

    private void UnsubscribeWebUiSession(ChatSessionState? session)
    {
        if (session is null)
        {
            return;
        }

        session.Messages.CollectionChanged -= OnWebUiMessagesChanged;
        foreach (ChatMessage message in session.Messages)
        {
            message.PropertyChanged -= OnWebUiMessagePropertyChanged;
        }
    }

    private void OnWebUiMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (ChatMessage message in e.OldItems)
            {
                message.PropertyChanged -= OnWebUiMessagePropertyChanged;
            }
        }

        // Add and Reset (reconcile / ReplaceAll) both need the current items
        // (re)subscribed, so just re-walk the collection.
        ChatSessionState? session;
        lock (_webUiSessionLock)
        {
            session = _webUiSession;
        }

        if (session is not null)
        {
            foreach (ChatMessage message in session.Messages)
            {
                message.PropertyChanged -= OnWebUiMessagePropertyChanged;
                message.PropertyChanged += OnWebUiMessagePropertyChanged;
            }
        }

        RaiseWebUiTranscriptChanged();
    }

    private void OnWebUiMessagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(ChatMessage.Content))
        {
            RaiseWebUiTranscriptChanged();
        }
    }

    /// <summary>
    /// Debounces the change notification. Streaming mutates the tail message on
    /// nearly every token; without this each token would fan a full transcript
    /// out to every connected browser.
    /// </summary>
    private void RaiseWebUiTranscriptChanged()
    {
        // Nothing is serving browsers, so there is no one to tell. Checked before
        // touching the dispatcher: streaming mutates the tail message on nearly
        // every token, and a master with the WebUI switched off should pay
        // nothing at all for this.
        if (TranscriptChanged is null)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RaiseWebUiTranscriptChanged);
            return;
        }

        _webUiResyncTimer ??= new DispatcherTimer { Interval = WebUiResyncInterval };
        _webUiResyncTimer.Stop();
        _webUiResyncTimer.Tick -= OnWebUiResyncTick;
        _webUiResyncTimer.Tick += OnWebUiResyncTick;
        _webUiResyncTimer.Start();
    }

    private void OnWebUiResyncTick(object? sender, EventArgs e)
    {
        _webUiResyncTimer?.Stop();

        try
        {
            TranscriptChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // A browser transport fault must never propagate into the view-model.
            AutomatonDebug.LogWarning($"[WebUi] transcript notification failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public string BuildTranscriptJson()
    {
        ChatSessionState? session;
        lock (_webUiSessionLock)
        {
            session = _webUiSession ?? _currentChatSession;
        }

        // Images are referenced, not inlined. A screenshot is a few hundred
        // kilobytes; carried in the transcript it would be re-sent on every
        // streamed delta. The path is relative so it resolves correctly whether
        // the page is served from the master's root or behind a proxy prefix.
        return WebChatTranscript.BuildJson(
            session,
            attachment => "webui/image/" + Uri.EscapeDataString(attachment.Id),
            song => "webui/audio/" + Uri.EscapeDataString(song.FileName),
            image => "webui/generated/" + Uri.EscapeDataString(image.FileName));
    }

    /// <inheritdoc />
    public Task<string?> GetTranscriptGeneratedPathAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Task.FromResult<string?>(null);
        }

        var found = Dispatcher.UIThread.CheckAccess()
            ? FindTranscriptGenerated(name)
            : Dispatcher.UIThread.Invoke(() => FindTranscriptGenerated(name));
        return Task.FromResult(found);
    }

    /// <summary>
    /// An image generate_image made in the conversation on show, by file name, if its file is inside
    /// the image library. A name is not a capability to read anything else.
    /// </summary>
    private string? FindTranscriptGenerated(string name)
    {
        var session = _webUiSession ?? _currentChatSession;
        if (session is null)
        {
            return null;
        }

        var configService = _serviceProvider?.GetService<IConfigService>();
        var folder = Core.Images.ImageGenerationService.Create(configService?.LoadOrCreateConfig().Images).OutputFolder;
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        foreach (ChatMessage message in session.Messages)
        {
            foreach (var image in message.GeneratedImages)
            {
                if (!string.Equals(image.FileName, name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!Path.GetFullPath(image.FilePath).StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(image.FilePath))
                {
                    AutomatonDebug.LogWarning($"[WebUi] image '{name}' is at {image.FilePath}, which is not a file in the image library {folder}; not serving it");
                    return null;
                }

                return image.FilePath;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public Task<string?> GetTranscriptSongPathAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Task.FromResult<string?>(null);
        }

        var found = Dispatcher.UIThread.CheckAccess()
            ? FindTranscriptSong(name)
            : Dispatcher.UIThread.Invoke(() => FindTranscriptSong(name));
        return Task.FromResult(found);
    }

    /// <summary>
    /// A song in the conversation on show, by file name, if its file is inside the
    /// music folder. Like images, a name is not a capability to read anything else.
    /// </summary>
    private string? FindTranscriptSong(string name)
    {
        var session = _webUiSession ?? _currentChatSession;
        if (session is null)
        {
            return null;
        }

        var configService = _serviceProvider?.GetService<IConfigService>();
        var folder = (configService?.LoadOrCreateConfig().Music ?? new MusicConfig()).ResolveOutputFolder();
        var library = new Core.Music.MusicLibrary(folder);

        foreach (ChatMessage message in session.Messages)
        {
            foreach (var song in message.Songs)
            {
                if (!string.Equals(song.FileName, name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!library.IsInFolder(song.FilePath) || !File.Exists(song.FilePath))
                {
                    AutomatonDebug.LogWarning($"[WebUi] song '{name}' is at {song.FilePath}, which is not a file in the music folder {folder}; not serving it");
                    return null;
                }

                return song.FilePath;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<WebUiImage?> GetTranscriptImageAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var found = Dispatcher.UIThread.CheckAccess()
            ? FindTranscriptImage(id)
            : Dispatcher.UIThread.Invoke(() => FindTranscriptImage(id));

        if (found is not null)
        {
            return found;
        }

        // Not held here. If the conversation belongs to another device, that
        // device has the bytes: a screenshot it took never travelled, because a
        // transcript carries only the metadata.
        return await FetchRemoteImageAsync(id);
    }

    /// <summary>
    /// Looks for an image among the messages on screen - in the message itself,
    /// then in the attachment store.
    /// </summary>
    /// <remarks>
    /// Only images in the conversation being shown are reachable. An id is not a
    /// capability to read whatever else the master holds.
    /// </remarks>
    private WebUiImage? FindTranscriptImage(string id)
    {
        var session = _webUiSession ?? _currentChatSession;
        if (session is null)
        {
            return null;
        }

        foreach (ChatMessage message in session.Messages)
        {
            foreach (var attachment in message.Attachments)
            {
                if (!attachment.IsImage || !string.Equals(attachment.Attachment.Id, id, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(attachment.Attachment.Base64Data))
                {
                    try
                    {
                        return new WebUiImage(
                            Convert.FromBase64String(attachment.Attachment.Base64Data!),
                            attachment.Attachment.MediaType);
                    }
                    catch (FormatException ex)
                    {
                        AutomatonDebug.LogWarning($"[WebUi] image '{id}' is not valid base64: {ex.Message}");
                        return null;
                    }
                }

                var stored = AttachmentStore.TryLoad(id);
                return stored is null ? null : new WebUiImage(stored, attachment.Attachment.MediaType);
            }
        }

        return null;
    }

    /// <summary>
    /// Asks the device that owns the current conversation for an attachment, and
    /// keeps what comes back.
    /// </summary>
    /// <remarks>
    /// Saved to the store on arrival, so this costs one round trip per image
    /// rather than one per view - and the desktop finds it locally afterwards.
    /// </remarks>
    private async Task<WebUiImage?> FetchRemoteImageAsync(string id)
    {
        var session = _webUiSession ?? _currentChatSession;
        if (session is null || !session.IsRemoteConversation || session.RemoteDevice is null || _serviceProvider is null)
        {
            // Which of these is false decides whether an image can ever arrive,
            // and none of them is visible from the browser's 404.
            AutomatonDebug.Log(
                $"[WebUi] not fetching '{id}': session={session is not null} " +
                $"remote={session?.IsRemoteConversation} device={session?.RemoteDevice?.DeviceName ?? "(none)"} " +
                $"services={_serviceProvider is not null}");
            return null;
        }

        var device = session.RemoteDevice;
        var mediaType = session.Messages
            .SelectMany(m => m.Attachments)
            .FirstOrDefault(a => string.Equals(a.Attachment.Id, id, StringComparison.Ordinal))
            ?.Attachment.MediaType ?? "application/octet-stream";

        try
        {
            var result = await _serviceProvider.GetRequiredService<RemoteSessionService>().QueryAsync(
                device.DeviceId,
                device.DeviceName,
                new SessionInputBody
                {
                    Kind = SessionInputBody.KindAttachmentGet,
                    AttachmentId = id,
                },
                recordInSession: false);

            if (!result.Success || string.IsNullOrWhiteSpace(result.Output))
            {
                AutomatonDebug.Log($"[WebUi] {device.DeviceName} did not return attachment '{id}'");
                return null;
            }

            var bytes = Convert.FromBase64String(result.Output.Trim());
            AttachmentStore.Save(id, bytes);
            AutomatonDebug.Log($"[WebUi] fetched '{id}' from {device.DeviceName} ({bytes.Length} bytes)");
            return new WebUiImage(bytes, mediaType);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[WebUi] could not fetch '{id}' from {device.DeviceName}: {ex.Message}");
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<WebUiSendResult> SendAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return WebUiSendResult.Rejected("Nothing to send.");
        }

        // Route through the composer exactly as voice auto-submit does, so slash
        // commands, Director mode, attachments and protocol dispatch all behave
        // identically to a message typed at the desktop.
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // Each refusal names the thing the person can actually do about it.
            // Dropping the message silently - which is what this did first - is
            // indistinguishable from the feature being broken.
            if (!IsConnected)
            {
                return WebUiSendResult.Rejected("Automaton is still starting up.");
            }

            if (_currentChatSession is null)
            {
                return WebUiSendResult.Rejected("No chat is open. Pick one from the list first.");
            }

            if (_currentChatSession.IsReadOnly)
            {
                return WebUiSendResult.Rejected("This chat is read-only.");
            }

            if (IsChatDirectorTypedTurnRunning)
            {
                return WebUiSendResult.Rejected("The Director is using the composer. Try again in a moment.");
            }

            InputText = text;
            SendMessageCommand.Execute(null);
            return WebUiSendResult.Ok();
        });
    }

    // ══════════════════════════════════════════════
    // Pairing prompt - the only way a browser gets in
    // ══════════════════════════════════════════════

    private WebUiSessionService? _webUiSessions;
    private readonly ConcurrentQueue<WebUiPairingRequest> _webUiPairingQueue = new();
    private WebUiPairingRequest? _webUiPairingCurrent;

    /// <summary>True while a browser is waiting to be approved or declined here.</summary>
    [ObservableProperty]
    private bool _showWebUiPairing;

    /// <summary>The six digits the browser is displaying. Must match before approving.</summary>
    [ObservableProperty]
    private string _webUiPairingCode = string.Empty;

    /// <summary>Address the request came from.</summary>
    [ObservableProperty]
    private string _webUiPairingOrigin = string.Empty;

    /// <summary>
    /// The caller's User-Agent. Attacker-controlled text, so it is shown as a
    /// hint about the browser and never as grounds to trust the request - the
    /// code is what identifies it.
    /// </summary>
    [ObservableProperty]
    private string _webUiPairingClient = string.Empty;

    /// <summary>
    /// Subscribes the desktop prompt to browser pairing attempts. Called once,
    /// as the master's WebUI is attached.
    /// </summary>
    public void AttachWebUiSessions(WebUiSessionService sessions)
    {
        if (_webUiSessions is not null)
        {
            return;
        }

        _webUiSessions = sessions;
        sessions.PairingRequested += OnWebUiPairingRequested;
        AutomatonDebug.Log("[WebUi] desktop pairing prompt attached");
    }

    private void OnWebUiPairingRequested(object? sender, WebUiPairingRequest request)
    {
        // Requests arrive on Kestrel threads and several browsers can ask at
        // once. Queue them and show one at a time: two prompts stacked on top of
        // each other is exactly the situation where the wrong one gets approved.
        _webUiPairingQueue.Enqueue(request);
        Dispatcher.UIThread.Post(PumpWebUiPairingQueue);
    }

    private void PumpWebUiPairingQueue()
    {
        if (_webUiPairingCurrent is not null)
        {
            return;
        }

        while (_webUiPairingQueue.TryDequeue(out var request))
        {
            // Skip anything that lapsed or was answered while it sat in the queue.
            if (request.Completion.IsCompleted)
            {
                continue;
            }

            _webUiPairingCurrent = request;
            WebUiPairingCode = request.Code;
            WebUiPairingOrigin = string.IsNullOrWhiteSpace(request.RemoteHost) ? "an unknown address" : request.RemoteHost;
            WebUiPairingClient = request.Label ?? "Unknown browser";
            ShowWebUiPairing = true;

            AutomatonDebug.Log($"[WebUi] prompting to pair browser from {request.RemoteHost}");
            return;
        }
    }

    /// <summary>Grants the waiting browser a session cookie.</summary>
    public void ApproveWebUiPairing() => ResolveWebUiPairing(approved: true);

    /// <summary>Turns the waiting browser away.</summary>
    public void DenyWebUiPairing() => ResolveWebUiPairing(approved: false);

    private void ResolveWebUiPairing(bool approved)
    {
        var request = _webUiPairingCurrent;
        _webUiPairingCurrent = null;

        ShowWebUiPairing = false;
        WebUiPairingCode = string.Empty;
        WebUiPairingOrigin = string.Empty;
        WebUiPairingClient = string.Empty;

        if (request is not null && _webUiSessions is not null)
        {
            if (approved)
            {
                _webUiSessions.Approve(request.Id);
            }
            else
            {
                _webUiSessions.Deny(request.Id);
            }

            AutomatonDebug.Log($"[WebUi] pairing {(approved ? "approved" : "denied")} for {request.RemoteHost}");
        }

        // Another browser may have been waiting behind this one.
        PumpWebUiPairingQueue();
    }

    /// <inheritdoc />
    public WebUiClearTarget DescribeClearTarget()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.Invoke(DescribeClearTarget);
        }

        var session = _currentChatSession;
        if (session is null || session.IsReadOnly)
        {
            return new WebUiClearTarget(false, string.Empty, 0);
        }

        return new WebUiClearTarget(
            true,
            ActiveThreadName ?? "this chat",
            session.Context?.Messages?.Count ?? session.Messages.Count);
    }

    /// <inheritdoc />
    public async Task ClearChatAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var session = _currentChatSession;
            if (session is null || session.IsReadOnly)
            {
                AutomatonDebug.LogWarning("[WebUi] clear ignored - no writable chat is open");
                return;
            }

            AutomatonDebug.Log($"[WebUi] browser cleared chat '{ActiveThreadName}'");

            // The browser has already asked; going through ClearConversation()
            // would raise a second prompt on the desktop.
            await ClearConversationConfirmedAsync(session);
        });
    }

    /// <inheritdoc />
    public void Stop()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (CanStopGeneration && StopGenerationCommand.CanExecute(null))
            {
                StopGenerationCommand.Execute(null);
            }
        });
    }
}
