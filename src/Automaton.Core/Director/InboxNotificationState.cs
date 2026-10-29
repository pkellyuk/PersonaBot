using Automaton.Core.Models;

namespace Automaton.Core.Director;

/// <summary>Persisted per-device notification history. A first snapshot establishes a quiet baseline.</summary>
public sealed class InboxNotificationState
{
    public Dictionary<string, InboxNotificationDeviceState> Devices { get; set; } = new(StringComparer.Ordinal);

    public InboxNotificationChanges Reconcile(string deviceId, IReadOnlyList<DirectorInboxEntry> items, bool canNotify)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentNullException.ThrowIfNull(items);
        var first = !Devices.TryGetValue(deviceId, out var state);
        if (first)
        {
            state = new InboxNotificationDeviceState();
            Devices[deviceId] = state;
        }

        var unread = items.Where(i => string.Equals(i.Status, "Unread", StringComparison.OrdinalIgnoreCase))
            .Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var removed = state!.Active.Where(id => !unread.Contains(id)).ToList();
        state.Active.ExceptWith(removed);
        var added = new List<DirectorInboxEntry>();
        foreach (var item in items.Where(i => !string.IsNullOrWhiteSpace(i.Id)))
        {
            if (first || !unread.Contains(item.Id))
            {
                state.Seen.Add(item.Id);
            }
            else if (canNotify && state.Seen.Add(item.Id))
            {
                state.Active.Add(item.Id);
                added.Add(item);
            }
        }

        return new InboxNotificationChanges(added, removed);
    }
}

public sealed class InboxNotificationDeviceState
{
    public HashSet<string> Seen { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> Active { get; set; } = new(StringComparer.Ordinal);
}

public sealed record InboxNotificationChanges(IReadOnlyList<DirectorInboxEntry> Added, IReadOnlyList<string> Removed);
