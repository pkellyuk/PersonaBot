using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

internal sealed record CliInboxOrigin(string DeviceId, bool Local);
internal sealed record CliInboxSource(string DeviceId, bool Local, string StateId);

/// <summary>CLI-owned provenance; a peer's chat identifier must never open a local namesake.</summary>
internal sealed class CliInboxOrigins
{
    private readonly ConfigDatabase _db = ConfigDatabase.Instance;
    internal string LocalDeviceId { get; }
    internal CliInboxOrigins(string? localDeviceId = null)
    {
        LocalDeviceId = localDeviceId ?? new DeviceIdentityService().LoadOrCreate().DeviceId;
        _db.Execute("CREATE TABLE IF NOT EXISTS CliInboxOrigins (ItemId TEXT PRIMARY KEY, DeviceId TEXT NOT NULL)");
    }
    internal CliInboxOrigin? Get(string id)
    {
        var device = _db.Query("SELECT DeviceId FROM CliInboxOrigins WHERE ItemId=@id", new SqliteParameter("@id", id)).FirstOrDefault()?["DeviceId"] as string;
        return device == null ? null : new(device, device == LocalDeviceId);
    }
    internal void Record(string id, string device)
        => _db.Execute("INSERT OR IGNORE INTO CliInboxOrigins(ItemId,DeviceId) VALUES(@id,@device)", new SqliteParameter("@id", id), new SqliteParameter("@device", device));

    internal void OnInbound(object? sender, ConnectionEnvelope envelope)
    {
        if (envelope.Type != ConnectionMessageTypes.InboxAlert || string.IsNullOrWhiteSpace(envelope.SourceDeviceId) || envelope.SourceDeviceId == LocalDeviceId ||
            !string.IsNullOrWhiteSpace(envelope.TargetDeviceId) && envelope.TargetDeviceId != LocalDeviceId) return;
        var item = ConnectionMessageSerializer.DeserializeBody<InboxAlertBody>(envelope)?.Item;
        if (item == null || string.IsNullOrWhiteSpace(item.Id)) return;
        // Core ignores duplicate stored ids. Do not relabel a local/legacy item
        // when a peer sends that id, or change the owner of an existing alert.
        if (Get(item.Id) == null && _db.ExecuteScalar<long>("SELECT COUNT(*) FROM Inbox WHERE Id=@id", new SqliteParameter("@id", item.Id)) != 0) return;
        Record(item.Id, envelope.SourceDeviceId);
    }
    internal async Task<CliInboxSource> Source(InboxItem item)
    {
        var origin = Get(item.Id) ?? throw new InvalidOperationException("This older alert has no verified origin. Inspect its source identifiers and choose the owning chat manually.");
        if (string.IsNullOrWhiteSpace(item.SourceSessionId)) throw new ArgumentException("This alert has no source conversation.");
        return new(origin.DeviceId, origin.Local, origin.Local ? await new CliCalendarService().LocalSource(item.SourceSessionId) : item.SourceSessionId);
    }
}
