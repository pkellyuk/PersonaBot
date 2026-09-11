using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// Test classes that draw with GDI+ run one at a time.
///
/// <see cref="GridOverlayPointerTests"/> asserts that two renders of the same view are
/// byte-identical, and GDI+ text drawing is not deterministic while another thread in the
/// process is drawing text too: with the computer-use test classes running in parallel
/// that assertion failed in about half of full runs, and never on its own. In the app a
/// session renders one view at a time, so this is purely a test-isolation concern.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GdiRenderingCollection
{
    public const string Name = "GDI+ rendering";
}
