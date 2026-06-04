using Automaton.UI.Surfaces;

namespace Automaton.Desktop.Controls;

/// <summary>
/// Desktop implementation of <see cref="IEmbeddedWebChatHostFactory"/>. Hands out
/// the platform-appropriate <see cref="IEmbeddedWebChatHost"/> — the Windows
/// WebView2-backed <see cref="EmbeddedWebView2Host"/>, or the WebKitGTK-backed
/// <see cref="LinuxEmbeddedWebChatHost"/> elsewhere — so the UI layer can host
/// the chat shell in-window without a direct dependency on either webview API.
/// </summary>
public sealed class EmbeddedWebChatHostFactory : IEmbeddedWebChatHostFactory
{
#if WINDOWS
    public IEmbeddedWebChatHost Create() => new EmbeddedWebView2Host();
#else
    public IEmbeddedWebChatHost Create() => new LinuxEmbeddedWebChatHost();
#endif
}
