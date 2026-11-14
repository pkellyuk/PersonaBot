using System.Text.Json;
using PersonaBot;
using Xunit;

/// <summary>
/// The app's own session (the default "personabot" project) in the test database: the one-time import
/// of the old JSON chat files, then saving and loading the session with its VM checkpoint. This is the
/// only test that uses the default project, so the import runs exactly once, here.
/// </summary>
[Collection(SessionCollection.Name)]
public sealed class SessionStoreDatabaseTests
{
    [Fact]
    public void JsonChatsAreImportedOnceThenTheSessionRoundTripsWithItsCheckpoint()
    {
        var root = TestDataFolder.Root;
        var chats = Path.Combine(root, "Chats");
        Directory.CreateDirectory(chats);
        var older = Guid.NewGuid().ToString("N");
        var open = Guid.NewGuid().ToString("N");
        var time = DateTimeOffset.Parse("2026-11-13T10:00:00+00:00");
        File.WriteAllText(Path.Combine(chats, "index.json"), JsonSerializer.Serialize(new
        {
            ActiveId = open,
            Chats = new[]
            {
                new SavedChat { Id = older, Title = "Basket test", Pinned = true, Renamed = true, Updated = time },
                new SavedChat { Id = open, Title = "Login test", Updated = time.AddHours(1) }
            }
        }));
        SessionStore.Save(new SessionState { Draft = "older draft", Transcript = [new("You", "Basket test", null, time)] }, Path.Combine(chats, older + ".json"));
        SessionStore.Save(new SessionState { Draft = "stale copy" }, Path.Combine(chats, open + ".json"));
        SessionStore.Save(new SessionState
        {
            SnapshotTag = "waiter-" + Guid.NewGuid().ToString("N"), CpuCount = 4, MemoryMb = 4096, Draft = "newest open draft",
            Transcript = [new("You", "Login test", null, time.AddHours(1))], Queue = [new QueuedMessage("q", "then logout", null, time)]
        }, Path.Combine(root, "session.json"));

        var loaded = SessionStore.Load()!;

        // session.json's copy of the open chat wins, and its checkpoint comes with it.
        Assert.Equal("newest open draft", loaded.Draft);
        Assert.StartsWith("waiter-", loaded.SnapshotTag);
        Assert.Equal(4, loaded.CpuCount);
        Assert.Equal("then logout", loaded.Queue.Single().Text);
        var store = new ChatStore();
        Assert.Equal(open, store.ActiveId);
        Assert.Equal([older, open], store.Chats.Select(c => c.Id));
        Assert.Equal("Basket test", store.Chats[0].Title);
        Assert.True(store.Chats[0].Pinned);
        Assert.Equal("older draft", store.Load(older).Draft);
        // The JSON files are kept as a backup, under new names.
        Assert.True(Directory.Exists(chats + ".imported"));
        Assert.True(File.Exists(Path.Combine(root, "session.json.imported")));
        Assert.False(File.Exists(Path.Combine(root, "session.json")));

        // Saving the session writes the open chat and the new checkpoint together.
        loaded.Draft = "after restart";
        loaded.SnapshotTag = "waiter-" + Guid.NewGuid().ToString("N");
        SessionStore.Save(loaded);
        var again = SessionStore.Load()!;
        Assert.Equal("after restart", again.Draft);
        Assert.Equal(loaded.SnapshotTag, again.SnapshotTag);
        Assert.Equal("after restart", new ChatStore().Load(open).Draft);
        Assert.Null(new ChatStore().Load(open).SnapshotTag);
    }
}
