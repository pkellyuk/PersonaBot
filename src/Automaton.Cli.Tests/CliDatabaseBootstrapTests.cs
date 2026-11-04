using Automaton.Cli.Services;
using Automaton.Core.Services;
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

    [Fact]
    public void Bootstrap_uses_an_isolated_profile_and_does_not_create_the_desktop_database()
    {
        Assert.Equal(Path.Combine(CliTestEnvironment.HomeDirectory, "configcli.db"), ConfigDatabase.Instance.DatabasePath);
        Assert.True(File.Exists(ConfigDatabase.Instance.DatabasePath));
        Assert.False(File.Exists(Path.Combine(CliTestEnvironment.HomeDirectory, "config.db")));
        CliDatabaseBootstrap.Configure(); // Repeated CLI initialization is harmless.
    }

    [Fact]
    public void Cli_checkpoint_connections_request_durable_WAL_commits()
    {
        Assert.Equal("wal", ConfigDatabase.Instance.ExecuteScalar<string>("PRAGMA journal_mode"));
        Assert.Equal(2L, ConfigDatabase.Instance.ExecuteScalar<long>("PRAGMA synchronous"));
        ConfigDatabase.ConfigureDatabaseFileName(CliDatabaseBootstrap.DatabaseFileName);
        ConfigDatabase.RequireDurableCommits();
        Assert.Equal(2L, ConfigDatabase.Instance.ExecuteScalar<long>("PRAGMA synchronous"));
    }
}
