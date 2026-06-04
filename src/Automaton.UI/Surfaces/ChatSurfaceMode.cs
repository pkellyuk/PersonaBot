namespace Automaton.UI.Surfaces;

/// <summary>
/// Selects which <see cref="IChatSurface"/> implementation is created by an
/// <see cref="IChatSurfaceFactory"/>.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW spec §12 (Surface Selection).
/// <list type="bullet">
///   <item><description><see cref="Native"/> — the existing in-process Avalonia chat control.</description></item>
///   <item><description><see cref="Web"/>    — a WebView2-hosted surface that renders the chat.</description></item>
///   <item><description><see cref="Auto"/>   — the host decides at runtime (e.g. based on capabilities).</description></item>
/// </list>
/// </remarks>
public enum ChatSurfaceMode
{
    /// <summary>
    /// Use the in-process Avalonia-based chat surface.
    /// </summary>
    Native,

    /// <summary>
    /// Use the WebView2-hosted chat surface.
    /// </summary>
    Web,

    /// <summary>
    /// Let the host (typically <see cref="IChatSurfaceFactory"/>) pick an
    /// implementation at runtime based on environment capabilities.
    /// </summary>
    Auto,
}
