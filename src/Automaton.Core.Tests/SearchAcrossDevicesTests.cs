using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The Ctrl+Shift+F search opening chats and reaching other devices: a stored conversation is
/// traced to its chat, and the remember_search / remember_get messages carry the dialog's
/// search and transcripts while still reading as before to a peer on an older version.
/// </summary>
public sealed class SearchAcrossDevicesTests : IDisposable
{
    private const string ProjectId = "project-1";

    private readonly string _directory = Directory.CreateTempSubdirectory("automaton-searchmesh-").FullName;
    private readonly ConfigDatabase _database;

    public SearchAcrossDevicesTests()
    {
        _database = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        _database.SaveProject(ProjectId, "Alpha", Path.Combine(_directory, "alpha"));
    }

    public void Dispose()
    {
        _database.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A connection still closing; the temp folder is left for the OS.
        }
    }

    private (string ThreadId, string StateId) AddThread(string name)
    {
        var id = Guid.NewGuid().ToString();
        var stateId = $"projects\\{ProjectId}\\{id}.json";
        _database.SaveThread(id, ProjectId, name, stateId, false, DateTime.UtcNow, DateTime.UtcNow);
        return (id, stateId);
    }

    [Fact]
    public void A_state_id_is_traced_to_its_chat_and_project()
    {
        var (threadId, stateId) = AddThread("Blender renders");

        var found = ChatLocator.FindByStateIds(_database, new[] { stateId });

        var chat = Assert.Single(found).Value;
        Assert.Equal(threadId, chat.ThreadId);
        Assert.Equal(ProjectId, chat.ProjectId);
        Assert.Equal("Blender renders", chat.Name);
        Assert.Equal("Alpha", chat.ProjectName);
        Assert.False(chat.IsArchived);
    }

    [Fact]
    public void A_state_id_matches_whichever_way_its_separators_lean()
    {
        var (threadId, stateId) = AddThread("Forward slashes");
        var written = stateId.Replace('\\', '/');

        var found = ChatLocator.FindByStateIds(_database, new[] { written });

        Assert.Equal(threadId, found[written].ThreadId);
    }

    [Fact]
    public void Conversations_that_are_not_chats_are_left_out()
    {
        var (_, stateId) = AddThread("A chat");

        var found = ChatLocator.FindByStateIds(_database, new[] { stateId, "director/main", string.Empty });

        Assert.Equal(new[] { stateId }, found.Keys);
    }

    [Fact]
    public void An_archived_chat_is_found_and_says_so()
    {
        var (threadId, stateId) = AddThread("Old work");
        _database.SetThreadArchived(threadId, archived: true);

        var found = ChatLocator.FindByStateIds(_database, new[] { stateId });

        Assert.True(found[stateId].IsArchived);
    }

    [Fact]
    public void A_detailed_search_survives_the_trip_across_the_mesh()
    {
        var request = new RememberSearchBody
        {
            Query = "stereo warp",
            MaxResults = 400,
            Global = true,
            Detailed = true,
            Semantic = true,
            Origins = new List<string> { "raw" },
            // A local midnight in summer time, as the date picker gives it: 23:00 UTC the day before.
            From = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.FromHours(1)).UtcDateTime,
            To = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.FromHours(1)).UtcDateTime
        };

        var envelope = ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.RememberSearch, "device-a", request, targetDeviceId: "device-b");
        var back = ConnectionMessageSerializer.DeserializeBody<RememberSearchBody>(Reparse(envelope))!;

        Assert.True(back.Detailed);
        Assert.True(back.Semantic);
        Assert.Equal(new[] { "raw" }, back.Origins);
        Assert.Equal(request.From, back.From);
        Assert.Equal(request.To, back.To);
    }

    [Fact]
    public void A_search_from_an_older_peer_is_not_detailed()
    {
        // What a peer that predates the dialog's mesh search sends: no detailed fields at all.
        const string json = "{\"query\":\"stereo\",\"maxResults\":10,\"source\":\"chats\",\"global\":true}";

        var body = System.Text.Json.JsonSerializer.Deserialize<RememberSearchBody>(json)!;

        Assert.False(body.Detailed);
        Assert.Null(body.Origins);
    }

    [Fact]
    public void A_detailed_answer_carries_hits_conversations_and_where_each_chat_is()
    {
        var response = new RememberSearchResponseBody
        {
            Hits =
            {
                new RememberSearchHitBody
                {
                    ConversationId = "session-1",
                    Role = "assistant",
                    Snippet = "the [stereo] warp",
                    MarkedSnippet = "the [stereo] warp",
                    StateId = "projects\\p\\t.json",
                    MessageId = "m-7",
                    MessageIndex = 7,
                    MatchKind = "semantic",
                    Distance = 0.25,
                    Importance = 8
                }
            },
            Conversations = new List<RememberSearchConversationBody>
            {
                new()
                {
                    SessionId = "session-1",
                    StateId = "projects\\p\\t.json",
                    Title = "VRX: first push",
                    MessageCount = 570,
                    Chat = new ChatLocation { ThreadId = "t", ProjectId = "p", Name = "VRX: first push", ProjectName = "vrdual" }
                }
            }
        };

        var envelope = ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.RememberSearchResponse, "device-b", response, targetDeviceId: "device-a");
        var back = ConnectionMessageSerializer.DeserializeBody<RememberSearchResponseBody>(Reparse(envelope))!;

        var hit = Assert.Single(back.Hits);
        Assert.Equal("m-7", hit.MessageId);
        Assert.Equal(7, hit.MessageIndex);
        Assert.Equal("semantic", hit.MatchKind);
        Assert.Equal(8, hit.Importance);
        var conversation = Assert.Single(back.Conversations!);
        Assert.Equal("t", conversation.Chat!.ThreadId);
        Assert.Equal("p", conversation.Chat.ProjectId);
        Assert.Equal(570, conversation.MessageCount);
    }

    [Fact]
    public void An_answer_from_an_older_peer_has_no_conversations()
    {
        const string json = "{\"hits\":[{\"conversationId\":\"s\",\"role\":\"user\",\"snippet\":\"x\",\"rank\":1,\"source\":\"chat\",\"timestamp\":\"\"}],\"totalMessagesIndexed\":5,\"indexedConversations\":1}";

        var body = System.Text.Json.JsonSerializer.Deserialize<RememberSearchResponseBody>(json)!;

        Assert.Null(body.Conversations);
        var hit = Assert.Single(body.Hits);
        Assert.Null(hit.StateId);
        Assert.Equal(-1, hit.MessageIndex);
    }

    [Fact]
    public void A_transcript_crosses_the_mesh_whole()
    {
        var response = new RememberGetResponseBody
        {
            Found = true,
            ConversationId = "session-1",
            Transcript = new ConversationTranscript
            {
                SessionId = "session-1",
                StateId = "projects\\p\\t.json",
                Messages =
                {
                    new ConversationTranscriptMessage { Index = 0, MessageId = "m-0", Role = "user", Content = "hello" },
                    new ConversationTranscriptMessage { Index = 1, MessageId = "m-1", Role = "system", Content = "summary", Origin = "compressed" }
                }
            }
        };

        var envelope = ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.RememberGetResponse, "device-b", response, targetDeviceId: "device-a");
        var back = ConnectionMessageSerializer.DeserializeBody<RememberGetResponseBody>(Reparse(envelope))!;

        Assert.NotNull(back.Transcript);
        Assert.Equal(new[] { "m-0", "m-1" }, back.Transcript!.Messages.Select(m => m.MessageId));
        Assert.True(back.Transcript.Messages[1].IsCompressed);
    }

    /// <summary>The envelope as the receiving device reads it from the socket's text.</summary>
    private static ConnectionEnvelope Reparse(string json)
    {
        return ConnectionMessageSerializer.DeserializeEnvelope(json)!;
    }
}
