using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>Keeps CLI persistence isolated from the desktop application's database.</summary>
internal static class CliDatabaseBootstrap
{
    internal const string DatabaseFileName = "configcli.db";

    internal static void Configure()
    {
        ConfigDatabase.ConfigureDatabaseFileName(DatabaseFileName);
        ConfigDatabase.RequireDurableCommits();
    }
}
