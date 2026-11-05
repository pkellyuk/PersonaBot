using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests;

[CollectionDefinition("Database durability", DisableParallelization = true)]
public sealed class DatabaseDurabilityCollection { }

[Collection("Database durability")]
public sealed class ConfigDatabaseDurabilityTests
{
    [Theory]
    [InlineData(false, 1L)]
    [InlineData(true, 2L)]
    public void Explicit_policy_applies_to_each_read_and_transaction_connection(bool durable, long expected)
    {
        InPrivateDirectory(directory =>
        {
            using var database = new ConfigDatabase(Path.Combine(directory, "policy.db"), durable);
            Assert.Equal("wal", database.ExecuteScalar<string>("PRAGMA journal_mode"));
            database.Execute("CREATE TABLE DurabilityProbe (Value INTEGER NOT NULL)");
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(expected, database.ExecuteScalar<long>("PRAGMA synchronous"));
                database.ExecuteInTransaction((connection, transaction) =>
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "PRAGMA synchronous";
                    Assert.Equal(expected, Convert.ToInt64(command.ExecuteScalar()));
                    command.CommandText = "INSERT INTO DurabilityProbe VALUES (1)";
                    command.ExecuteNonQuery();
                });
            }
            Assert.Equal(3L, database.ExecuteScalar<long>("SELECT COUNT(*) FROM DurabilityProbe"));
        });
    }

    [Fact]
    public void Existing_constructor_retains_normal_policy_beside_an_opted_in_database()
    {
        InPrivateDirectory(directory =>
        {
            using var durable = new ConfigDatabase(Path.Combine(directory, "durable.db"), true);
            using var normal = new ConfigDatabase(Path.Combine(directory, "existing.db"));
            Assert.Equal(2L, durable.ExecuteScalar<long>("PRAGMA synchronous"));
            Assert.Equal(1L, normal.ExecuteScalar<long>("PRAGMA synchronous"));
            Assert.Equal(2L, durable.ExecuteScalar<long>("PRAGMA synchronous"));
        });
    }

    private static void InPrivateDirectory(Action<string> action)
    {
        var prefix = Path.Combine(Path.GetTempPath(), "Automaton.Durability.Tests");
        var directory = Path.Combine(prefix, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try { action(directory); }
        finally
        {
            SqliteConnection.ClearAllPools();
            var resolved = Path.GetFullPath(directory);
            Assert.StartsWith(Path.GetFullPath(prefix) + Path.DirectorySeparatorChar, resolved);
            Directory.Delete(resolved, recursive: true);
        }
    }
}
