using System;
using Automaton.Core.Services;

namespace Automaton.UI.Surfaces;

/// <summary>
/// Default composition root for <see cref="IChatSurface"/> instances.
/// Resolves a concrete surface implementation for the requested
/// <see cref="ChatSurfaceMode"/>, honouring platform capability for
/// web-hosted surfaces.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW spec §12 (Surface Selection).
/// <list type="bullet">
///   <item><description><see cref="ChatSurfaceMode.Native"/> — always returns a <see cref="NativeChatSurface"/>.</description></item>
///   <item><description><see cref="ChatSurfaceMode.Web"/> — returns a <see cref="WebChatSurface"/> on Windows; on non-Windows hosts it logs a warning and falls back to <see cref="NativeChatSurface"/>.</description></item>
///   <item><description><see cref="ChatSurfaceMode.Auto"/> — picks <see cref="WebChatSurface"/> on Windows and <see cref="NativeChatSurface"/> elsewhere, without warning.</description></item>
/// </list>
/// </remarks>
public sealed class ChatSurfaceFactory : IChatSurfaceFactory
{
    /// <inheritdoc />
    public IChatSurface Create(ChatSurfaceMode mode)
    {
        IChatSurface surface;
        switch (mode)
        {
            case ChatSurfaceMode.Native:
                surface = new NativeChatSurface();
                AutomatonDebug.Log("ChatSurfaceFactory.Create resolved Native (requested Native)");
                return surface;

            case ChatSurfaceMode.Web:
                if (OperatingSystem.IsWindows())
                {
                    surface = new WebChatSurface();
                    AutomatonDebug.Log("ChatSurfaceFactory.Create resolved Web (requested Web, Windows host)");
                    return surface;
                }

                AutomatonDebug.Log("ChatSurfaceFactory.Create WARNING: Web requested on non-Windows host, falling back to Native");
                surface = new NativeChatSurface();
                AutomatonDebug.Log("ChatSurfaceFactory.Create resolved Native (requested Web, non-Windows fallback)");
                return surface;

            case ChatSurfaceMode.Auto:
                if (OperatingSystem.IsWindows())
                {
                    surface = new WebChatSurface();
                    AutomatonDebug.Log("ChatSurfaceFactory.Create resolved Web (requested Auto, Windows host)");
                    return surface;
                }

                surface = new NativeChatSurface();
                AutomatonDebug.Log("ChatSurfaceFactory.Create resolved Native (requested Auto, non-Windows host)");
                return surface;

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown ChatSurfaceMode");
        }
    }
}
