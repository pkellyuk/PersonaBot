using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// Every test class that starts an Avalonia headless session belongs here. Each test opens its
/// own session, and xUnit runs classes in parallel by default; two sessions at once collide, so a
/// full run either left these tests out of its count (111 of 141 reported) or hung on them,
/// while each class passed when run alone. In one non-parallel collection they run one at a time.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AvaloniaHeadlessCollection
{
    public const string Name = "Avalonia headless";
}
