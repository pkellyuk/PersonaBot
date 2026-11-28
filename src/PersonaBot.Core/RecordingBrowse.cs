namespace PersonaBot;

public enum RecordingSort { Newest, Oldest, HighestPriority, LowestPriority, Category }

public static class RecordingBrowse
{
    public static IReadOnlyList<(Recording Recording, int Frame)> Find(IEnumerable<Recording> recordings, string query,
        RecordingCategory? category, int? priority, RecordingKind? kind, RecordingSort sort, CancellationToken token)
    {
        var filtered = recordings.Where(item =>
            (category == null || item.Classification.Category == category) &&
            (priority == null || item.Classification.Priority == priority) &&
            (kind == null || item.Kind == kind)).ToArray();
        var newest = filtered.OrderByDescending(item => item.StartedAt);
        var ordered = sort switch
        {
            RecordingSort.Oldest => filtered.OrderBy(item => item.StartedAt),
            RecordingSort.HighestPriority => newest.OrderByDescending(item => item.Classification.Priority),
            RecordingSort.LowestPriority => newest.OrderBy(item => item.Classification.Priority),
            RecordingSort.Category => newest.OrderBy(item => RecordingClassification.DisplayLabel(item.Classification.Category), StringComparer.CurrentCultureIgnoreCase),
            _ => newest
        };
        if (string.IsNullOrWhiteSpace(query)) return ordered.Select(item => (item, 0)).ToArray();

        var frames = RecordingTags.Search(filtered, query, token)
            .GroupBy(match => match.Recording.Id)
            .ToDictionary(group => group.Key, group => group.Last().Spans[0].Frame);
        var text = query.Trim();
        return ordered.Where(item => frames.ContainsKey(item.Id) || item.IssueNotes.Contains(text, StringComparison.OrdinalIgnoreCase))
            .Select(item => (item, frames.GetValueOrDefault(item.Id))).ToArray();
    }
}
