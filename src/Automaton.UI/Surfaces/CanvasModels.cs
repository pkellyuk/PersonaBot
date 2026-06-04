namespace Automaton.UI.Surfaces;

/// <summary>
/// Operations a <see cref="CanvasDirectivePayload"/> may request of the
/// receiving chat surface.
/// </summary>
/// <remarks>XCHATWEBVIEW spec §7 (Canvas Directives).</remarks>
public enum CanvasOp
{
    /// <summary>
    /// Create a new artifact from scratch.
    /// </summary>
    Create,

    /// <summary>
    /// Apply a partial patch to an existing artifact.
    /// </summary>
    Patch,

    /// <summary>
    /// Replace the entire content of an existing artifact.
    /// </summary>
    Replace,

    /// <summary>
    /// Append content to an existing artifact.
    /// </summary>
    Append,

    /// <summary>
    /// Remove an artifact from the canvas.
    /// </summary>
    Remove,

    /// <summary>
    /// Stream incremental content for an artifact.
    /// </summary>
    Stream,
}

/// <summary>
/// Self-contained canvas mutation instruction delivered to a chat surface via
/// <c>ChatSurfaceEvent.CanvasDirective</c>.
/// </summary>
/// <remarks>
/// XCHATWEBVIEW spec §7 (Canvas Directives). The payload is intentionally
/// minimal so the surface (native or WebView) can apply it without needing to
/// look up additional model-side state.
/// </remarks>
/// <param name="ArtifactId">Stable identifier of the artifact being mutated.</param>
/// <param name="ArtifactType">Logical type of the artifact (e.g. "code", "markdown", "diff").</param>
/// <param name="Op">The <see cref="CanvasOp"/> to perform.</param>
/// <param name="Content">Optional content body; <see langword="null"/> for operations that do not carry body data (e.g. <see cref="CanvasOp.Remove"/>).</param>
public sealed record CanvasDirectivePayload(
    string ArtifactId,
    string ArtifactType,
    CanvasOp Op,
    string? Content);
