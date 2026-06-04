using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Surfaces;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

/// <summary>
/// XCHATWEBVIEW in-app surfaces.
///
/// "Open Web Chat" command (increment 9): opens the live web Shell in the
/// separate WebView2 window via <see cref="ILiveWebChatController"/>.
///
/// In-window embedded surface (increment 10): a <see cref="ShowWebChat"/> toggle
/// shows an overlay <c>ContentControl</c> in <c>ChatView</c> hosting an
/// <see cref="IEmbeddedWebChatHost"/>. Rather than the live event bus (which only
/// fires for local generation), the embed MIRRORS the active
/// <see cref="ChatSessionState"/>'s messages and pushes a full
/// <c>TranscriptReset</c> to the Shell whenever they change. This keeps the web
/// surface consistent with the native bubbles for BOTH local and remote chats
/// (remote content arrives via received deltas + transcript reconcile, not the
/// SystemEvents stream the bus listens to).
/// </summary>
public partial class MainWindowViewModel
{
    [ObservableProperty]
    private bool _showWebChat;

    [ObservableProperty]
    private Control? _embeddedWebHostControl;

    private bool _embedWired;
    private IEmbeddedWebChatHost? _embedHost;
    private ChatSessionState? _embedSession;
    private DispatcherTimer? _embedResyncTimer;

    // The "Web view" ToggleButton two-way binds IsChecked to ShowWebChat, so the
    // click sets ShowWebChat directly. React here to create/wire the embedded host
    // the first time it is switched on. (A separate command double-toggled it.)
    partial void OnShowWebChatChanged(bool value)
    {
        if (value)
        {
            EnsureEmbed();
        }
    }

    private void EnsureEmbed()
    {
        if (_embedWired)
        {
            return;
        }

        var factory = _serviceProvider?.GetService<IEmbeddedWebChatHostFactory>();
        if (factory is null)
        {
            AutomatonDebug.Log("[WebChat] embed factory unavailable");
            return;
        }

        var session = _currentChatSession;
        var host = factory.Create();
        _embedHost = host;
        _embedSession = session;
        host.MessageReceived += OnEmbedHostMessage;
        EmbeddedWebHostControl = host.Control;

        if (session is not null)
        {
            session.Messages.CollectionChanged += OnEmbedMessagesChanged;
            foreach (ChatMessage m in session.Messages)
            {
                SubscribeEmbedMessage(m);
            }
        }

        _embedWired = true;
        AutomatonDebug.Log("[WebChat] embedded host wired (session mirror)");

        // Push the existing transcript once the Shell has had time to load.
        DispatcherTimer.RunOnce(PushEmbedTranscript, System.TimeSpan.FromMilliseconds(1200));
    }

    // Messages posted from the web shell (window.chrome.webview.postMessage).
    // Currently just "copyText": the embedded webview can't be drag-selected on
    // Linux (offscreen renderer), so the shell's per-message Copy button routes
    // the raw text here and the host writes it to the platform clipboard.
    private void OnEmbedHostMessage(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("type", out var typeEl)
                || typeEl.GetString() != "copyText")
            {
                return;
            }

            var text = doc.RootElement.TryGetProperty("text", out var textEl)
                ? textEl.GetString() ?? string.Empty
                : string.Empty;

            Dispatcher.UIThread.Post(() =>
            {
                var clipboard = Avalonia.Controls.TopLevel.GetTopLevel(EmbeddedWebHostControl)?.Clipboard;
                if (clipboard != null)
                {
                    _ = Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
                }
            });
        }
        catch (System.Exception ex)
        {
            AutomatonDebug.Log($"[WebChat] embed host message ignored: {ex.Message}");
        }
    }

    private void SubscribeEmbedMessage(ChatMessage m)
    {
        m.PropertyChanged -= OnEmbedMessagePropertyChanged;
        m.PropertyChanged += OnEmbedMessagePropertyChanged;
    }

    private void OnEmbedMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (ChatMessage m in e.OldItems)
            {
                m.PropertyChanged -= OnEmbedMessagePropertyChanged;
            }
        }

        // On Add and on Reset (reconcile/ReplaceAll), (re)subscribe current items.
        if (_embedSession is not null)
        {
            foreach (ChatMessage m in _embedSession.Messages)
            {
                SubscribeEmbedMessage(m);
            }
        }

        ScheduleEmbedResync();
    }

    private void OnEmbedMessagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(ChatMessage.Content))
        {
            ScheduleEmbedResync();
        }
    }

    // Debounce rapid changes (streaming) into one transcript push.
    private void ScheduleEmbedResync()
    {
        if (_embedHost is null)
        {
            return;
        }

        _embedResyncTimer ??= new DispatcherTimer { Interval = System.TimeSpan.FromMilliseconds(150) };
        _embedResyncTimer.Stop();
        _embedResyncTimer.Tick -= OnEmbedResyncTick;
        _embedResyncTimer.Tick += OnEmbedResyncTick;
        _embedResyncTimer.Start();
    }

    private void OnEmbedResyncTick(object? sender, System.EventArgs e)
    {
        _embedResyncTimer?.Stop();
        PushEmbedTranscript();
    }

    private void PushEmbedTranscript()
    {
        IEmbeddedWebChatHost? host = _embedHost;
        ChatSessionState? session = _embedSession;
        if (host is null || session is null)
        {
            return;
        }

        try
        {
            var messages = new List<object>();
            foreach (ChatMessage m in session.Messages)
            {
                string role = m.Kind == ChatMessage.ChatMessageKind.User ? "User" : "Assistant";
                messages.Add(new { role, content = m.Content ?? string.Empty });
            }

            string json = JsonSerializer.Serialize(new { @event = "TranscriptReset", messages });
            _ = host.PushAsync(json);
        }
        catch (System.Exception ex)
        {
            AutomatonDebug.Log($"[WebChat] PushEmbedTranscript failed: {ex.Message}");
        }
    }

    // Tears the embedded host down so its (single, shared) Control is detached
    // from the ChatView ContentControl before any navigation re-binds it into a
    // different ChatView instance (which would throw in Avalonia.Win32). Also
    // unsubscribes the session mirror. Idempotent.
    private void ResetWebChatEmbedOnNavigation()
    {
        if (!_embedWired && _embedHost is null && EmbeddedWebHostControl is null && !ShowWebChat)
        {
            return;
        }

        _embedResyncTimer?.Stop();

        if (_embedHost is not null)
        {
            _embedHost.MessageReceived -= OnEmbedHostMessage;
        }

        if (_embedSession is not null)
        {
            _embedSession.Messages.CollectionChanged -= OnEmbedMessagesChanged;
            foreach (ChatMessage m in _embedSession.Messages)
            {
                m.PropertyChanged -= OnEmbedMessagePropertyChanged;
            }
        }

        ShowWebChat = false;
        EmbeddedWebHostControl = null;
        _embedHost = null;
        _embedSession = null;
        _embedWired = false;
        AutomatonDebug.Log("[WebChat] embed reset on navigation");
    }

    [RelayCommand]
    private async Task OpenLiveWebChat()
    {
        var controller = _serviceProvider?.GetService<ILiveWebChatController>();
        if (controller is null)
        {
            AutomatonDebug.Log("[WebChat] controller unavailable");
            return;
        }

        await controller.OpenAsync();
    }
}
