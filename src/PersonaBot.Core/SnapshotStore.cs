using System.Diagnostics;

namespace PersonaBot;

/// <summary>A desktop snapshot as the snapshot manager shows it: QEMU's checkpoint plus PersonaBot's name and note.</summary>
public sealed record DesktopSnapshot(string Tag, string Name, string Note, string Size, DateTimeOffset? Saved);

/// <summary>
/// Names and notes for desktop snapshots (PERSONAS.md §2). The snapshots themselves live in the VM's
/// disk (QEMU internal checkpoints, tags "personabot-…"); this keeps what people call them in PersonaBot's
/// database, so a rename never touches QEMU.
/// </summary>
public static class SnapshotStore
{
    /// <summary>What a snapshot without a name is called: the ones the app took on close before that stopped.</summary>
    public const string UnnamedLabel = "Saved when PersonaBot closed";

    /// <summary>A snapshot's name as the person reads it: the unnamed label is stored in English and shown translated.</summary>
    public static string DisplayName(string name) => name == UnnamedLabel ? Loc.Text("Saved when PersonaBot closed") : name;

    /// <summary>Joins the VM's checkpoints with their names, newest first. Names for checkpoints that no longer exist are dropped.</summary>
    public static IReadOnlyList<DesktopSnapshot> Describe(IReadOnlyList<GuestCheckpoint> checkpoints)
    {
        ArgumentNullException.ThrowIfNull(checkpoints);
        System.Diagnostics.Trace.WriteLine($"SnapshotStore.Describe enter: {checkpoints.Count} checkpoint(s)");
        var db = PersonaBotDatabase.EnsureReady();
        var names = db.Query("SELECT Tag, Name, Note FROM PersonaBotSnapshots")
            .ToDictionary(row => (string)row["Tag"]!, row => (Name: (string)row["Name"]!, Note: (string)row["Note"]!));
        var present = checkpoints.Select(c => c.Tag).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in names.Keys.Where(tag => !present.Contains(tag)).ToList())
        {
            db.Execute("DELETE FROM PersonaBotSnapshots WHERE Tag = @Tag", ChatStore.P("@Tag", stale));
            Trace.WriteLine($"SnapshotStore.Describe: forgot the name of missing snapshot {stale}");
        }
        var snapshots = checkpoints
            .Select(c => names.TryGetValue(c.Tag, out var n) ? new DesktopSnapshot(c.Tag, n.Name, n.Note, c.Size, c.Saved) : new DesktopSnapshot(c.Tag, UnnamedLabel, "", c.Size, c.Saved))
            .OrderByDescending(s => s.Saved ?? DateTimeOffset.MinValue)
            .ToList();
        Trace.WriteLine($"SnapshotStore.Describe exit: {snapshots.Count} snapshot(s), {snapshots.Count(s => s.Name == UnnamedLabel)} unnamed");
        return snapshots;
    }

    /// <summary>Records or replaces a snapshot's name and note.</summary>
    public static void Name(string tag, string name, string note = "")
    {
        if (!GuestShellText.IsCheckpointTag(tag))
        {
            Trace.TraceWarning($"SnapshotStore.Name: refused tag '{tag}'");
            throw new ArgumentException("Invalid snapshot tag.", nameof(tag));
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            Trace.TraceWarning($"SnapshotStore.Name: refused an empty name for {tag}");
            throw new ArgumentException(Loc.Text("Enter a snapshot name."), nameof(name));
        }
        ArgumentNullException.ThrowIfNull(note);
        PersonaBotDatabase.EnsureReady().Execute(@"INSERT INTO PersonaBotSnapshots (Tag, Name, Note, CreatedAt) VALUES (@Tag, @Name, @Note, @Now)
                ON CONFLICT(Tag) DO UPDATE SET Name = excluded.Name, Note = excluded.Note",
            ChatStore.P("@Tag", tag), ChatStore.P("@Name", name.Trim()), ChatStore.P("@Note", note.Trim()), ChatStore.P("@Now", DateTime.UtcNow.ToString("O")));
        Trace.WriteLine($"SnapshotStore.Name: {tag} = '{name.Trim()}'");
    }

    public static void Forget(string tag)
    {
        if (!GuestShellText.IsCheckpointTag(tag))
        {
            Trace.TraceWarning($"SnapshotStore.Forget: refused tag '{tag}'");
            throw new ArgumentException("Invalid snapshot tag.", nameof(tag));
        }
        PersonaBotDatabase.EnsureReady().Execute("DELETE FROM PersonaBotSnapshots WHERE Tag = @Tag", ChatStore.P("@Tag", tag));
        Trace.WriteLine($"SnapshotStore.Forget: {tag}");
    }

    /// <summary>A new QEMU checkpoint tag.</summary>
    public static string NewTag()
    {
        var tag = GuestNames.NewCheckpointTag();
        Trace.WriteLine($"SnapshotStore.NewTag: {tag}");
        return tag;
    }
}
