using System.Threading.Tasks;
using Avalonia.Controls;
using Automaton.Core.Services;
using Automaton.UI.Surfaces;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Increment 9 (XCHATWEBVIEW) "Open Web Chat" command: resolves the
/// Desktop-side <see cref="ILiveWebChatController"/> out of the shared
/// <see cref="IServiceProvider"/> and asks it to open the live web Shell
/// in the existing WebView2 window. The default chat UI is left
/// untouched; this only adds a button to launch the in-app web chat
/// surface when the user explicitly asks for it.
///
/// Increment 10b: in-window embedded web chat surface. A
/// <see cref="ShowWebChat"/> flag toggles an overlay <c>ContentControl</c>
/// in <c>ChatView</c> that hosts a <see cref="IEmbeddedWebChatHost"/>
/// created via the platform-specific
/// <see cref="IEmbeddedWebChatHostFactory"/>. The embedded host is
/// wired exactly once: its <c>PushAsync</c> sink is fed by the shared
/// <see cref="ChatSurfaceEventBus"/> via <see cref="ChatSurfaceBridge"/>
/// and the matching <see cref="ChatSurfaceProducer"/> is started so
/// the Shell receives the same event stream the live controller does.
/// </summary>
public partial class MainWindowViewModel
{
    [ObservableProperty]
    private bool _showWebChat;

    [ObservableProperty]
    private Control? _embeddedWebHostControl;

    private bool _embedWired;
    private IEmbeddedWebChatHost? _embedHost;
    private ChatSurfaceEventBus? _embedBus;
    private Action<ChatSurfaceEvent>? _embedHandler;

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
        var bus = _serviceProvider?.GetService<ChatSurfaceEventBus>();
        var producer = _serviceProvider?.GetService<ChatSurfaceProducer>();
        if (factory is null || bus is null || producer is null)
        {
            AutomatonDebug.Log("[WebChat] embed deps unavailable");
            return;
        }

        var host = factory.Create();
        _embedHost = host;
        _embedBus = bus;
        _embedHandler = e => { _ = host.PushAsync(ChatSurfaceBridge.ToBridgeJson(e)); };
        EmbeddedWebHostControl = host.Control;
        bus.EventPublished += _embedHandler;
        producer.Start();
        _embedWired = true;
        AutomatonDebug.Log("[WebChat] embedded host wired");
    }

    // Tears the embedded host down so its (single, shared) Control is detached
    // from the ChatView ContentControl before any navigation re-binds it into a
    // different ChatView instance. Detaching the Control triggers
    // DestroyNativeControlCore -> the WebView2 controller closes. Idempotent.
    private void ResetWebChatEmbedOnNavigation()
    {
        if (!_embedWired && _embedHost is null && EmbeddedWebHostControl is null && !ShowWebChat)
        {
            return;
        }

        if (_embedBus is not null && _embedHandler is not null)
        {
            _embedBus.EventPublished -= _embedHandler;
        }

        ShowWebChat = false;
        EmbeddedWebHostControl = null;
        _embedHost = null;
        _embedBus = null;
        _embedHandler = null;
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
