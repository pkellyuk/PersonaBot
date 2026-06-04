using System;
using Avalonia.Controls;
using Automaton.Core.Services;

namespace Automaton.UI.Surfaces;

/// <summary>
/// In-process Avalonia chat surface. Hosts the existing data-bound
/// <c>ChatView</c> inside a placeholder <see cref="ContentControl"/> until
/// the wiring increment replaces the host with the real control.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW spec §3 (Surface Abstraction) and §12 (Surface Selection).
/// <para>
/// This is the increment 2 skeleton: the surface is constructed, exposed via
/// <see cref="RootControl"/>, and is wired to the
/// <see cref="ChatSurfaceEventBus"/>. <see cref="Apply"/> is a logging
/// no-op because the live view-model pipeline drives the native control
/// directly; bus wiring to a real data-bound sink arrives in a later
/// increment.
/// </para>
/// </remarks>
public sealed class NativeChatSurface : IChatSurface
{
    private readonly ContentControl _root;

    /// <summary>
    /// Initialises a new native surface with an empty placeholder
    /// <see cref="ContentControl"/>. The data-bound chat view will be
    /// assigned as the placeholder's content in a later increment.
    /// </summary>
    public NativeChatSurface()
    {
        _root = new ContentControl();
        AutomatonDebug.Log("NativeChatSurface constructed (placeholder ContentControl)");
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

        AutomatonDebug.Log($"NativeChatSurface.Apply (no-op sink) type={evt.GetType().Name} conversationId={evt.ConversationId} seq={evt.Seq}");
    }

    /// <inheritdoc />
    public void Reset()
    {
        AutomatonDebug.Log("NativeChatSurface.Reset");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        AutomatonDebug.Log("NativeChatSurface.Dispose");
    }
}
