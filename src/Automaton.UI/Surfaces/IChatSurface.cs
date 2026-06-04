using System;
using Avalonia.Controls;

namespace Automaton.UI.Surfaces;

/// <summary>
/// A pluggable chat surface that can render a conversation and apply
/// <see cref="ChatSurfaceEvent"/>s emitted by
/// <see cref="ChatSurfaceEventBus"/>.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW spec §3 (Surface Abstraction) and §12 (Surface Selection).
/// Implementations may be in-process Avalonia controls or a WebView2 host;
/// consumers depend only on this interface and on
/// <see cref="RootControl"/> for visual tree integration.
/// </remarks>
public interface IChatSurface : IDisposable
{
    /// <summary>
    /// The Avalonia <see cref="Control"/> that hosts this surface and should
    /// be added to the visual tree by the caller.
    /// </summary>
    Control RootControl { get; }

    /// <summary>
    /// Applies a single semantic event to the surface, mutating its visual
    /// state as appropriate (append text delta, register tool call, reset
    /// transcript, etc.).
    /// </summary>
    /// <param name="evt">The event to apply.</param>
    void Apply(ChatSurfaceEvent evt);

    /// <summary>
    /// Clears the surface back to an empty state, ready for a new
    /// conversation.
    /// </summary>
    void Reset();
}

/// <summary>
/// Creates <see cref="IChatSurface"/> instances for a given
/// <see cref="ChatSurfaceMode"/>.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW spec §3 (Surface Abstraction) and §12 (Surface Selection).
/// The factory is the single composition root for surface instances and is
/// responsible for honouring the requested <see cref="ChatSurfaceMode"/>.
/// </remarks>
public interface IChatSurfaceFactory
{
    /// <summary>
    /// Creates a chat surface appropriate for <paramref name="mode"/>.
    /// </summary>
    /// <param name="mode">The mode describing which implementation to build.</param>
    /// <returns>A new <see cref="IChatSurface"/> ready to receive events.</returns>
    IChatSurface Create(ChatSurfaceMode mode);
}
