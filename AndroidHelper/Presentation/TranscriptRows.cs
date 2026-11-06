namespace AndroidHelper.Presentation;

/// <summary>Stable identities for recycled rows; group updates cannot remove unrelated live notices.</summary>
public sealed class TranscriptRows<T>(Func<T, string?> key, Func<T, string?> group, Func<T, T, bool> same)
{
    public sealed record Row(long Id, T Item);
    private readonly List<Row> _rows = [];
    private long _nextId;
    public int Count => _rows.Count;
    public Row this[int index] => _rows[index];
    public int IndexOf(long id) => _rows.FindIndex(row => row.Id == id);
    public void Add(T item) => _rows.Add(new(++_nextId, item));
    public void Clear() => _rows.Clear();

    public void ReplaceAll(IEnumerable<T> items) => Replace(0, _rows.Count, items);

    public void ReplaceGroup(string identity, IEnumerable<T> items)
    {
        var first = _rows.FindIndex(row => group(row.Item) == identity);
        var old = _rows.Where(row => group(row.Item) == identity).ToArray();
        if (first < 0) first = _rows.Count;
        var replacement = Reconcile(items, old);
        _rows.RemoveAll(row => group(row.Item) == identity);
        _rows.InsertRange(Math.Min(first, _rows.Count), replacement);
    }

    private void Replace(int start, int count, IEnumerable<T> items)
    {
        var replacement = Reconcile(items, _rows.Skip(start).Take(count).ToArray());
        _rows.RemoveRange(start, count);
        _rows.InsertRange(start, replacement);
    }

    private List<Row> Reconcile(IEnumerable<T> items, IReadOnlyList<Row> old)
    {
        var available = old.Where(row => key(row.Item) != null)
            .GroupBy(row => key(row.Item)!).ToDictionary(rows => rows.Key, rows => new Queue<Row>(rows));
        var result = new List<Row>();
        foreach (var item in items)
        {
            if (key(item) is { } identity && available.TryGetValue(identity, out var matches) && matches.Count > 0)
            {
                var prior = matches.Dequeue();
                result.Add(new(prior.Id, same(prior.Item, item) ? prior.Item : item));
            }
            else result.Add(new(++_nextId, item));
        }
        return result;
    }
}

/// <summary>Only the newest request for the still-selected chat may replace its visible transcript.</summary>
public sealed class TranscriptLoadGate
{
    public sealed record Ticket(long Version, string Chat);
    private long _version;
    public Ticket Begin(string chat) => new(++_version, chat);
    public bool IsCurrent(Ticket ticket, string chat) => ticket.Version == _version && ticket.Chat == chat;
    public void Invalidate() => _version++;
}
