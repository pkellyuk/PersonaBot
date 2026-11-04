using Xunit;

namespace Automaton.Cli.Tests;

// Terminal.Gui's driver, main loop, focus and color tables are process-global.
// Serializing classes inside "Tui" alone still allows other collections to
// construct views concurrently (including the no-Init startup regressions).
[CollectionDefinition("Tui", DisableParallelization = true)]
public sealed class TuiTestCollection;
