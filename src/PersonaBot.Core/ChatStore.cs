using System.Text.Json;

namespace PersonaBot;

public sealed class SavedChat
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "New chat";
    public bool Pinned { get; set; }
    public bool Renamed { get; set; }
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Conversations share one desktop; their files never contain VM checkpoints.</summary>
public sealed class ChatStore
{
    private sealed class Index
    {
        public string? ActiveId { get; set; }
        public List<SavedChat> Chats { get; set; } = [];
    }
    private readonly string _directory;
    private readonly Index _index;
    public ChatStore(string? directory = null, SessionState? legacy = null)
    {
        _directory = directory ?? Path.Combine(Settings.Root, "Chats");
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "index.json");
        var exists = File.Exists(path);
        _index = exists ? JsonSerializer.Deserialize<Index>(File.ReadAllText(path)) ?? throw new IOException("Chat list is empty.") : new();
        foreach (var chat in _index.Chats) _ = StatePath(chat.Id);
        if (_index.Chats.Count == 0) Create(legacy: exists ? null : legacy);
        if (!_index.Chats.Any(c => c.Id == _index.ActiveId)) Activate(Chats[0].Id);
    }
    public IReadOnlyList<SavedChat> Chats => _index.Chats.OrderByDescending(c => c.Pinned).ThenByDescending(c => c.Updated).ToList();
    public string ActiveId => _index.ActiveId!;
    public SessionState Load(string id) { Find(id); return SessionStore.Load(StatePath(id)) ?? new(); }
    public SavedChat Create(SessionState? legacy = null)
    {
        var chat = new SavedChat();
        _index.Chats.Add(chat); _index.ActiveId = chat.Id;
        Save(chat.Id, legacy ?? new());
        return chat;
    }
    public void Save(string id, SessionState state)
    {
        var chat = Find(id);
        // Clone so saving a chat cannot modify the VM checkpoint held by the caller.
        var copy = JsonSerializer.Deserialize<SessionState>(JsonSerializer.Serialize(state))!;
        copy.SnapshotTag = null; copy.FrozenFrame = null;
        SessionStore.Save(copy, StatePath(id));
        chat.Updated = DateTimeOffset.UtcNow;
        var first = state.Transcript.FirstOrDefault(e => e.Role == "You")?.Text;
        if (!chat.Renamed && !string.IsNullOrWhiteSpace(first)) chat.Title = first.Replace('\r', ' ').Replace('\n', ' ')[..Math.Min(first.Length, 70)];
        Persist();
    }
    public void Activate(string id) { Find(id); _index.ActiveId = id; Persist(); }
    public void Rename(string id, string title)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Enter a chat name.");
        var chat = Find(id); chat.Title = title.Trim(); chat.Renamed = true; Persist();
    }
    public void Pin(string id, bool pinned) { Find(id).Pinned = pinned; Persist(); }
    public void Delete(string id)
    {
        var chat = Find(id); _index.Chats.Remove(chat);
        if (_index.ActiveId == id) _index.ActiveId = Chats.FirstOrDefault()?.Id;
        if (_index.Chats.Count == 0) Create(); else Persist();
        File.Delete(StatePath(id));
    }
    private SavedChat Find(string id) => _index.Chats.FirstOrDefault(c => c.Id == id) ?? throw new ArgumentException("Chat does not exist.");
    private string StatePath(string id) => Guid.TryParseExact(id, "N", out _) ? Path.Combine(_directory, id + ".json") : throw new IOException("Invalid chat identifier.");
    private void Persist()
    {
        var path = Path.Combine(_directory, "index.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(_index));
        File.Move(path + ".tmp", path, true);
    }
}
