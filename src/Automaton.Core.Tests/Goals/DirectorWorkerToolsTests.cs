using System.Collections.Generic;
using Automaton.AI.Director;
using Xunit;

namespace Automaton.Core.Tests.Goals;

/// <summary>The Director knows what its workers' tools are, so it can delegate knowingly.</summary>
public sealed class DirectorWorkerToolsTests
{
    private static readonly List<(string Id, string Description)> Tools =
    [
        ("write_file", "Writes a file to disk. Creates folders as needed."),
        ("generate_music", "Makes a song with ACE-Step.\nTakes a prompt and lyrics."),
        ("bash", "Runs a shell command"),
        ("Bash", "A duplicate under another case"),
        ("", "no id")
    ];

    [Fact]
    public void Detailed_ListsEveryToolOnce_InOrder_WithItsFirstSentence()
    {
        var section = DirectorConversationService.DescribeWorkerTools(Tools, detailed: true, directorCanCallThem: false);

        Assert.StartsWith("What your workers can do.", section);
        Assert.Contains("you cannot call them yourself", section);
        Assert.Contains("\n- bash: Runs a shell command", section);
        Assert.Contains("\n- generate_music: Makes a song with ACE-Step.", section);
        Assert.Contains("\n- write_file: Writes a file to disk.", section);
        Assert.DoesNotContain("Creates folders", section);
        Assert.DoesNotContain("duplicate", section);
        Assert.True(section.IndexOf("- bash", System.StringComparison.Ordinal) < section.IndexOf("- generate_music", System.StringComparison.Ordinal));
        Assert.True(section.IndexOf("- generate_music", System.StringComparison.Ordinal) < section.IndexOf("- write_file", System.StringComparison.Ordinal));
    }

    [Fact]
    public void ForTheSmallLocalModel_OnlyTheNamesAreListed()
    {
        var section = DirectorConversationService.DescribeWorkerTools(Tools, detailed: false, directorCanCallThem: false);

        Assert.EndsWith("\nbash, generate_music, write_file", section);
        Assert.DoesNotContain("Writes a file", section);
    }

    [Fact]
    public void WithFullToolAccess_TheDirectorIsToldItCanCallThemToo()
    {
        var section = DirectorConversationService.DescribeWorkerTools(Tools, detailed: false, directorCanCallThem: true);

        Assert.Contains("you can call them too", section);
    }

    [Fact]
    public void ALongDescription_IsCut_AndNoToolsMeansNoSection()
    {
        var section = DirectorConversationService.DescribeWorkerTools([("huge", new string('x', 400))], detailed: true, directorCanCallThem: false);

        Assert.Contains("- huge: " + new string('x', 159) + "…", section);
        Assert.Equal(string.Empty, DirectorConversationService.DescribeWorkerTools([], detailed: true, directorCanCallThem: false));
    }
}
