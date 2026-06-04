using System;
using System.IO;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.UI.Surfaces;

namespace Automaton.Desktop.Services;

/// <summary>
/// Desktop-side implementation of <see cref="ILiveWebChatController"/>.
/// Opens the embedded <c>WebChatShell.html</c> inside the in-app
/// WebView2 window and subscribes the live <see cref="ChatSurfaceEventBus"/>
/// to the same WebView so the Shell renders the real conversation
/// (assistant text deltas, tool calls, status, etc.) instead of a
/// synthetic one.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW increment 9: this is the working, proven-infra form
/// of the in-app live web chat launcher. The controller only owns the
/// &quot;open the Shell and start the wire-up&quot; step; the bus
/// already owns sequence numbering and the bridge already owns the
/// JSON shape. Pushes are deliberately fire-and-forget; strict
/// in-order delivery and back-pressure are later refinements.
/// </remarks>
public sealed class LiveWebChatController : ILiveWebChatController
{
    private readonly IRuntimeWebViewService _webView;
    private readonly ChatSurfaceEventBus _bus;
    private readonly ChatSurfaceProducer _producer;
    private bool _wired;

    /// <summary>
    /// Creates a new controller bound to the shared WebView service,
    /// event bus, and live producer. The controller does not open
    /// the Shell until <see cref="OpenAsync"/> is invoked.
    /// </summary>
    /// <param name="webView">The in-app WebView service.</param>
    /// <param name="bus">The semantic event bus that the Shell subscribes to.</param>
    /// <param name="producer">The producer that turns <c>SystemEvents</c> into bus events.</param>
    /// <exception cref="ArgumentNullException">Thrown when any argument is <see langword="null"/>.</exception>
    public LiveWebChatController(
        IRuntimeWebViewService webView,
        ChatSurfaceEventBus bus,
        ChatSurfaceProducer producer)
    {
        _webView = webView ?? throw new ArgumentNullException(nameof(webView));
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
        _producer = producer ?? throw new ArgumentNullException(nameof(producer));
    }

    /// <inheritdoc />
    public async Task OpenAsync()
    {
        AutomatonDebug.Log("LiveWebChatController.OpenAsync enter");

        using var s = typeof(LiveWebChatController).Assembly.GetManifestResourceStream("WebChatShell.html");
        if (s is null)
        {
            AutomatonDebug.LogError("LiveWebChatController: embedded WebChatShell.html resource not found");
            AutomatonDebug.Log("LiveWebChatController.OpenAsync exit (no shell)");
            return;
        }

        string html;
        using (var reader = new StreamReader(s))
        {
            html = await reader.ReadToEndAsync();
        }

        await _webView.OpenAsync(new RuntimeWebViewOpenRequest
        {
            Html = html,
            Title = "Automaton Web Chat",
        });

        // Give the WebView a brief moment to finish parsing + running the
        // shell script so window.automaton is defined when we start
        // pushing events.
        await Task.Delay(1200);
        await _webView.ExecuteScriptAsync("window.automaton.reset();");

        if (!_wired)
        {
            _wired = true;
            _bus.EventPublished += OnBusEvent;
            _producer.Start();
            AutomatonDebug.Log("LiveWebChatController: wired bus + producer to WebView");
        }

        AutomatonDebug.Log("LiveWebChatController.OpenAsync exit");
    }

    private void OnBusEvent(ChatSurfaceEvent e)
    {
        // Fire-and-forget: strict ordering and back-pressure are a
        // later refinement. Errors are logged, not propagated, so a
        // transient WebView hiccup cannot tear down the bus.
        _ = PushAsync(e);
    }

    private async Task PushAsync(ChatSurfaceEvent e)
    {
        try
        {
            string json = ChatSurfaceBridge.ToBridgeJson(e);
            await _webView.ExecuteScriptAsync($"window.automaton.applyEvent({json});");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[LiveWebChat] push failed: {ex.Message}");
        }
    }
}
