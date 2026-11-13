using PersonaBot;
using Xunit;

public sealed class ChatStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "waiter-chats-" + Guid.NewGuid().ToString("N"));
    [Fact]
    public void MigratesLegacyOnceAndKeepsConversationsSeparateFromCheckpoint()
    {
        var legacy = new SessionState { SnapshotTag = "waiter-test", Draft = "original draft", Transcript = [new("You", "Test checkout", null, DateTimeOffset.Now)] };
        var store = new ChatStore(_directory, legacy);
        var first = store.ActiveId;
        Assert.Null(store.Load(first).SnapshotTag);
        Assert.Equal("Test checkout", store.Chats.Single().Title);
        var second = store.Create().Id;
        store.Save(second, new SessionState { Draft = "second draft" });
        store = new ChatStore(_directory, legacy);
        Assert.Equal(second, store.ActiveId);
        Assert.Equal("original draft", store.Load(first).Draft);
        Assert.Equal("second draft", store.Load(second).Draft);
    }
    [Fact]
    public void RenameAndPinPersistAndExplicitNameSurvivesSaving()
    {
        var store = new ChatStore(_directory);
        var first = store.ActiveId; store.Create();
        store.Rename(first, "Checkout regression"); store.Pin(first, true);
        store.Save(first, new SessionState { Transcript = [new("You", "Different prompt", null, DateTimeOffset.Now)] });
        store = new ChatStore(_directory);
        Assert.Equal(first, store.Chats[0].Id);
        Assert.True(store.Chats[0].Pinned);
        Assert.Equal("Checkout regression", store.Chats[0].Title);
    }
    [Fact]
    public void DeletingLastChatCreatesEmptyChatAndDoesNotRemigrateLegacy()
    {
        var store = new ChatStore(_directory);
        var deleted = store.ActiveId;
        store.Delete(deleted);
        Assert.False(File.Exists(Path.Combine(_directory, deleted + ".json")));
        store = new ChatStore(_directory, new SessionState { Draft = "must not return" });
        Assert.Single(store.Chats);
        Assert.NotEqual(deleted, store.ActiveId);
        Assert.Equal("", store.Load(store.ActiveId).Draft);
    }
    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
