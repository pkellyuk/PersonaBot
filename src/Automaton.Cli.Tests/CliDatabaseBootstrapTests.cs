using Automaton.Cli.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class CliDatabaseBootstrapTests
{
    [Fact]
    public void Cli_uses_a_distinct_database_filename()
    {
        Assert.Equal("configcli.db", CliDatabaseBootstrap.DatabaseFileName);
        Assert.NotEqual("config.db", CliDatabaseBootstrap.DatabaseFileName);
    }
}
