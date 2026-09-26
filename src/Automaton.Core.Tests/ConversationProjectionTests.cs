using System;
using System.IO;
using System.Linq;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// A conversation is stored twice: the JSON blob in ConversationState, which is the
/// authority, and the ConversationMessages projection, which is what the loader reads.
///
/// On 26 Sept a live 168-message chat was found stored as blob 168 / projection 1. It
/// loaded as a single message, and every attempt to send was then refused by the
/// destructive-save guard for trying to overwrite 168 messages with one. Two defects
/// combined: the prune had no floor, and the loader only distrusted a projection that was
/// completely empty.
/// </summary>
public sealed class ConversationProjectionTests
{
    [Theory]
    // The failure that happened, and the shapes either side of it.
    [InlineData(168, 1, true)]
    [InlineData(272, 98, true)]
    [InlineData(168, 168, false)]
    [InlineData(168, 167, false)]
    // Compaction legitimately shortens a conversation - but it shortens the blob too, so
    // the two stay in step and this must not fire.
    [InlineData(40, 40, false)]
    // Short conversations are left alone: a save in flight is not corruption.
    [InlineData(4, 0, false)]
    [InlineData(5, 0, false)]
    // No opinion available (no JSON1 extension, unparseable blob) changes nothing.
    [InlineData(-1, 0, false)]
    public void TruncationIsJudgedAgainstTheBlobNotTheProjection(int blob, int projection, bool expected)
    {
        Assert.Equal(expected, ConversationPersistenceService.ProjectionLooksTruncated(blob, projection));
    }

    [Fact]
    public void TheBlobsMessagesCanBeCountedWithoutLoadingIt()
    {
        using var db = new TempDatabase();
        db.SeedConversation("chat-1", messages: 168);

        Assert.Equal(168, db.Database.CountStateBlobMessages("chat-1"));
        Assert.Equal(-1, db.Database.CountStateBlobMessages("no-such-chat"));
    }

    [Fact]
    public void AProjectionCanBeCounted()
    {
        using var db = new TempDatabase();
        db.SeedConversation("chat-1", messages: 3);
        db.SeedProjection("chat-1", rows: 3);

        Assert.Equal(3, db.Database.CountConversationMessages("chat-1"));
        Assert.Equal(0, db.Database.CountConversationMessages("no-such-chat"));
    }

    [Fact]
    public void PruningToAHandfulOfMessagesIsRefusedWhenTheBlobHoldsHundreds()
    {
        // The exact sequence that lost the projection: the blob still holds the whole
        // conversation, and a save arrives carrying one message.
        using var db = new TempDatabase();
        db.SeedConversation("chat-1", messages: 168);
        db.SeedProjection("chat-1", rows: 168);

        Assert.True(ConversationPersistenceService.ProjectionLooksTruncated(
            db.Database.CountStateBlobMessages("chat-1"),
            1));

        // And the prune itself, when it is allowed to run, is what does the damage - so the
        // guard is the only thing standing between those two numbers and 167 deleted rows.
        db.Database.PruneConversationMessagesExcept("chat-1", new[] { "msg-0" });
        Assert.Equal(1, db.Database.CountConversationMessages("chat-1"));
    }

    [Fact]
    public void ACompactedConversationIsNotMistakenForALostOne()
    {
        // Compaction rewrites the blob as well, so both sides shrink together and the
        // guard stays out of the way. Were it judged against the projection instead, this
        // would be refused and compaction would never stick.
        using var db = new TempDatabase();
        db.SeedConversation("chat-1", messages: 40);
        db.SeedProjection("chat-1", rows: 168);

        Assert.False(ConversationPersistenceService.ProjectionLooksTruncated(
            db.Database.CountStateBlobMessages("chat-1"),
            40));
    }

    [Fact]
    public void AFailureInsideOneScopeRollsBackEveryStatementItMade()
    {
        // The guarantee that was missing: the blob write and the projection writes used to
        // be separate commits, so a throw between them left the blob ahead for good.
        using var db = new TempDatabase();
        db.SeedConversation("chat-1", messages: 168);
        db.SeedProjection("chat-1", rows: 168);

        Assert.Throws<InvalidOperationException>(() => db.Database.ExecuteInTransaction((_, _) =>
        {
            // Issued through the ordinary public API, which is how every helper in a save
            // writes - they enlist in the open transaction rather than committing alone.
            db.Database.Execute("UPDATE ConversationState SET State = '{\"messages\":[]}' WHERE Id = 'chat-1'");
            db.Database.PruneConversationMessagesExcept("chat-1", new[] { "msg-0" });

            throw new InvalidOperationException("the projection write failed");
        }));

        Assert.Equal(168, db.Database.CountStateBlobMessages("chat-1"));
        Assert.Equal(168, db.Database.CountConversationMessages("chat-1"));
    }

    [Fact]
    public void AReadInsideTheScopeSeesTheScopesOwnWrites()
    {
        // The prune guard measures the incoming messages against the blob written moments
        // earlier in the same transaction, so that read has to see uncommitted data.
        using var db = new TempDatabase();
        db.SeedConversation("chat-1", messages: 4);

        db.Database.ExecuteInTransaction((_, _) =>
        {
            db.Database.Execute(
                "UPDATE ConversationState SET State = '{\"messages\":[{\"id\":\"a\"},{\"id\":\"b\"},{\"id\":\"c\"},{\"id\":\"d\"},{\"id\":\"e\"},{\"id\":\"f\"}]}' WHERE Id = 'chat-1'");

            Assert.Equal(6, db.Database.CountStateBlobMessages("chat-1"));
        });

        Assert.Equal(6, db.Database.CountStateBlobMessages("chat-1"));
    }

    [Fact]
    public void ANestedScopeJoinsTheOuterOneRatherThanCommittingEarly()
    {
        // ReplaceConversationMessages and RecordFullTranscript both open their own scope.
        // If a nested one committed, the outer save would be only partly protected.
        using var db = new TempDatabase();
        db.SeedConversation("chat-1", messages: 8);

        Assert.Throws<InvalidOperationException>(() => db.Database.ExecuteInTransaction((_, _) =>
        {
            db.Database.ExecuteInTransaction((_, _) =>
                db.Database.Execute("UPDATE ConversationState SET Revision = 99 WHERE Id = 'chat-1'"));

            throw new InvalidOperationException("the outer save failed");
        }));

        var revision = db.Database.Query("SELECT Revision FROM ConversationState WHERE Id = 'chat-1'");
        Assert.Equal(1L, Convert.ToInt64(revision[0]["Revision"]));
    }

    private sealed class TempDatabase : IDisposable
    {
        private readonly string _directory;

        public TempDatabase()
        {
            _directory = Path.Combine(Path.GetTempPath(), "automaton-projection-tests", Guid.NewGuid().ToString("N"));
            Database = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        }

        public ConfigDatabase Database { get; }

        public void SeedConversation(string stateId, int messages)
        {
            var items = string.Join(",", Enumerable.Range(0, messages)
                .Select(i => $"{{\"id\":\"msg-{i}\",\"role\":\"user\",\"content\":\"m{i}\"}}"));

            var now = DateTime.UtcNow.ToString("O");
            Database.Execute(
                "INSERT INTO ConversationState (Id, State, Revision, CreatedAt, UpdatedAt) VALUES (@Id, @State, 1, @Now, @Now)",
                new SqliteParameter("@Id", stateId),
                new SqliteParameter("@State", $"{{\"messages\":[{items}]}}"),
                new SqliteParameter("@Now", now));
        }

        public void SeedProjection(string stateId, int rows)
        {
            var now = DateTime.UtcNow.ToString("O");
            for (var i = 0; i < rows; i++)
            {
                Database.Execute(
                    "INSERT INTO ConversationMessages (Id, StateId, MessageIndex, MessageId, Role, Content, CreatedAt) " +
                    "VALUES (@Id, @StateId, @Index, @MessageId, 'user', 'm', @Now)",
                    new SqliteParameter("@Id", Guid.NewGuid().ToString()),
                    new SqliteParameter("@StateId", stateId),
                    new SqliteParameter("@Index", i),
                    new SqliteParameter("@MessageId", $"msg-{i}"),
                    new SqliteParameter("@Now", now));
            }
        }

        public void Dispose()
        {
            Database.Dispose();
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
                // A held file handle is not worth failing a passing test over.
            }
        }
    }
}
