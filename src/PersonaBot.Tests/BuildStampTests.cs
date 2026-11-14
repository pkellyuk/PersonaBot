using System.Reflection;
using PersonaBot;
using Xunit;

/// <summary>Every build is named by its commit and date, shown beside the logo (as Automaton does).</summary>
public sealed class BuildStampTests
{
    [Fact]
    public void TheBuildIsStampedWithItsCommit()
    {
        var id = Automaton.Core.BuildInfo.Id;
        Assert.Matches(@"^[0-9a-f]{7}-\d{4}-\d{2}-\d{2}$", id);
        Assert.StartsWith(id[..7], Automaton.Core.BuildInfo.Commit);
        // PersonaBot's own assemblies carry the same stamp as Automaton's, from the one build.
        foreach (var assembly in new[] { typeof(Settings).Assembly, typeof(PersonaBotView).Assembly, typeof(WindowsPlatform).Assembly })
        {
            var stamp = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "AutomatonBuildId").Value;
            Assert.Equal(id, stamp);
        }
    }
}
