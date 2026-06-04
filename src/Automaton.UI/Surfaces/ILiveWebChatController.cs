using System.Threading.Tasks;

namespace Automaton.UI.Surfaces;

/// <summary>
/// Host-side controller that opens the live web Shell inside the
/// in-app WebView and wires it to the in-process
/// <see cref="ChatSurfaceEventBus"/> so the Shell renders the real
/// conversation rather than a synthetic one.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW increment 9: the interface lives in <c>Automaton.UI</c>
/// (the layer that exposes the bus + bridge), while the concrete
/// implementation lives in <c>Automaton.Desktop</c>, which is the only
/// layer that knows how to talk to the concrete
/// <c>DesktopRuntimeWebViewService</c>. This keeps the layering rule
/// (UI -&gt; Core, Desktop -&gt; UI) intact.
/// </remarks>
public interface ILiveWebChatController
{
    /// <summary>
    /// Opens the web Shell (idempotent: a second call is a no-op after
    /// the first successful open until the host tears it down).
    /// </summary>
    Task OpenAsync();
}
