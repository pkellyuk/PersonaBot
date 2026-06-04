using System;
using Avalonia.Controls;
using Automaton.Core.Services;

namespace Automaton.UI.Surfaces;

/// <summary>
/// WebView2-hosted chat surface. Renders the conversation inside an
/// embedded web view (increment 4). The increment 2 skeleton exposes a
/// single placeholder <see cref="TextBlock"/> so the surface is
/// visually present in the host layout and can be unit-tested for
/// factory selection without instantiating any WebView2 component.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW spec §5 (Web Surface) and §13 (Web Surface Lifecycle).
/// <para>
/// At this stage <see cref="Apply"/>, <see cref="Reset"/> and
/// <see cref="Dispose"/> are logging-only no-ops; the real DOM bridge and
/// message protocol arrive in increment 4.
/// </para>
/// </remarks>
public sealed class WebChatSurface : IChatSurface
{
    private readonly TextBlock _root;

    /// <summary>
    /// Initialises a new web surface with a single placeholder
    /// <see cref="TextBlock"/> indicating the WebView2 host is not yet
    /// implemented.
    /// </summary>
    public WebChatSurface()
    {
        _root = new TextBlock
        {
            Text = "Web chat surface \u2014 not yet implemented"
        };
        AutomatonDebug.Log("WebChatSurface constructed (placeholder TextBlock)");
    }

    /// <inheritdoc />
    public Control RootControl => _root;

    /// <inheritdoc />
    public void Apply(ChatSurfaceEvent evt)
    {
        if (evt is null)
        {
            return;
        }

        AutomatonDebug.Log($"WebChatSurface.Apply (no-op sink) type={evt.GetType().Name} conversationId={evt.ConversationId} seq={evt.Seq}");
    }

    /// <inheritdoc />
    public void Reset()
    {
        AutomatonDebug.Log("WebChatSurface.Reset");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        AutomatonDebug.Log("WebChatSurface.Dispose");
    }
}
