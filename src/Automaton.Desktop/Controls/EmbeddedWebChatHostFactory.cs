using Automaton.UI.Surfaces;

namespace Automaton.Desktop.Controls;

/// <summary>
/// Desktop implementation of <see cref="IEmbeddedWebChatHostFactory"/>.
/// Hands out <see cref="EmbeddedWebView2Host"/> instances backed by the
/// Windows WebView2 runtime so the UI layer can host the chat shell
/// in-window without taking a direct dependency on the WebView2 APIs.
/// </summary>
public sealed class EmbeddedWebChatHostFactory : IEmbeddedWebChatHostFactory
{
    public IEmbeddedWebChatHost Create() => new EmbeddedWebView2Host();
}
