using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// Every class that starts an Avalonia headless session joins this collection. Avalonia's
/// application and platform state is process-wide, so two sessions started at once by xunit's
/// parallel classes deadlock the run: on 4-5 Nov 2026 the suite sat for hours with
/// <see cref="NativeChatTests"/> and <see cref="PagedTranscriptMergeTests"/> both mid-test and
/// no thread doing anything. One at a time, and never alongside another collection.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AvaloniaHeadlessCollection
{
    public const string Name = "Avalonia headless";
}
