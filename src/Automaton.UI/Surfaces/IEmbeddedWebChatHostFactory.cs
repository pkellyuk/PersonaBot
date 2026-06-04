namespace Automaton.UI.Surfaces;

/// <summary>
/// Resolves a platform-specific <see cref="IEmbeddedWebChatHost"/> for
/// in-window web chat hosting. Desktop wiring lives in
/// <c>Automaton.Desktop.Controls.EmbeddedWebChatHostFactory</c>; this
/// UI-layer interface keeps the view model platform-agnostic.
/// </summary>
public interface IEmbeddedWebChatHostFactory
{
    IEmbeddedWebChatHost Create();
}
