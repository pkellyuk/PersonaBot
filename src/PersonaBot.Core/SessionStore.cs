using System.Text.Json;
using Automaton.Core.Interfaces;

namespace PersonaBot;

public sealed class SessionState
{
    public int Version { get; set; } = 1;
    public string? SnapshotTag { get; set; }
    public int CpuCount { get; set; }
    public int MemoryMb { get; set; }
    public List<Message> History { get; set; } = [];
    public List<Message> PendingInstructions { get; set; } = [];
    public List<TranscriptEntry> Transcript { get; set; } = [];
    public string Draft { get; set; } = "";
    public byte[]? Attachment { get; set; }
    public byte[]? FrozenFrame { get; set; }
    public bool Interrupted { get; set; }
    public bool AiPaused { get; set; }
    /// <summary>Messages still waiting in the chat's queue. Restored held: they never start on their own after reopening.</summary>
    public List<QueuedMessage> Queue { get; set; } = [];
}

public sealed record TranscriptEntry(string Role, string Text, byte[]? Image, DateTimeOffset Time);

public static class SessionStore
{
    public static string DefaultPath => Path.Combine(Settings.Root, "session.json");
    public static SessionState? Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path)) return null;
        var state = JsonSerializer.Deserialize<SessionState>(File.ReadAllText(path)) ?? throw new IOException("The saved session is empty.");
        if (state.Version != 1) throw new IOException("This saved session needs a compatible PersonaBot version.");
        if (state.SnapshotTag != null && (!GuestShellText.IsCheckpointTag(state.SnapshotTag) || state.CpuCount is < 1 or > 256 || state.MemoryMb is < 1024 or > 131072))
            throw new IOException("The saved VM checkpoint configuration is invalid.");
        return state;
    }
    public static void Save(SessionState state, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, state);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }
}
