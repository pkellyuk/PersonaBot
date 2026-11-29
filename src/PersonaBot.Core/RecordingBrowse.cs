using System.Diagnostics;

namespace PersonaBot;

public enum RecordingSort { Newest, Oldest, HighestPriority, LowestPriority, Category }

/// <summary>
/// Which recordings the issue-status filter keeps: all of them, those at one status, or those with none. Open,
/// InProgress and Closed follow <see cref="RecordingIssueStatus"/>'s order, after Any.
/// </summary>
public enum RecordingIssueFilter { Any, Open, InProgress, Closed, NoStatus }

public static class RecordingBrowse
{
    /// <summary>Whether a recording with <paramref name="status"/> passes <paramref name="filter"/>.</summary>
    public static bool Keeps(RecordingIssueFilter filter, RecordingIssueStatus? status) => filter switch
    {
        RecordingIssueFilter.Any => true,
        RecordingIssueFilter.Open => status == RecordingIssueStatus.Open,
        RecordingIssueFilter.InProgress => status == RecordingIssueStatus.InProgress,
        RecordingIssueFilter.Closed => status == RecordingIssueStatus.Closed,
        RecordingIssueFilter.NoStatus => status == null,
        _ => throw new ArgumentOutOfRangeException(nameof(filter), filter, "Unknown issue-status filter.")
    };

    public static IReadOnlyList<(Recording Recording, int Frame)> Find(IEnumerable<Recording> recordings, string query,
        RecordingCategory? category, int? priority, RecordingKind? kind, RecordingIssueFilter issueStatus, RecordingSort sort, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(recordings);
        ArgumentNullException.ThrowIfNull(query);
        if (!Enum.IsDefined(issueStatus)) throw new ArgumentOutOfRangeException(nameof(issueStatus), issueStatus, "Unknown issue-status filter.");
        Trace.WriteLine($"RecordingBrowse.Find enter: query {query.Length} chars, category {category?.ToString() ?? "any"}, priority {priority?.ToString() ?? "any"}, " +
            $"media {kind?.ToString() ?? "any"}, issue status {issueStatus}, sort {sort}");
        var filtered = recordings.Where(item =>
            (category == null || item.Classification.Category == category) &&
            (priority == null || item.Classification.Priority == priority) &&
            (kind == null || item.Kind == kind) &&
            Keeps(issueStatus, item.IssueStatus)).ToArray();
        var newest = filtered.OrderByDescending(item => item.StartedAt);
        var ordered = sort switch
        {
            RecordingSort.Oldest => filtered.OrderBy(item => item.StartedAt),
            RecordingSort.HighestPriority => newest.OrderByDescending(item => item.Classification.Priority),
            RecordingSort.LowestPriority => newest.OrderBy(item => item.Classification.Priority),
            RecordingSort.Category => newest.OrderBy(item => RecordingClassification.DisplayLabel(item.Classification.Category), StringComparer.CurrentCultureIgnoreCase),
            _ => newest
        };
        if (string.IsNullOrWhiteSpace(query))
        {
            var all = ordered.Select(item => (item, 0)).ToArray();
            Trace.WriteLine($"RecordingBrowse.Find exit: {all.Length} of {filtered.Length} filtered, no search");
            return all;
        }

        var frames = RecordingTags.Search(filtered, query, token)
            .GroupBy(match => match.Recording.Id)
            .ToDictionary(group => group.Key, group => group.Last().Spans[0].Frame);
        var text = query.Trim();
        var found = ordered.Where(item => frames.ContainsKey(item.Id) || item.IssueNotes.Contains(text, StringComparison.OrdinalIgnoreCase))
            .Select(item => (item, frames.GetValueOrDefault(item.Id))).ToArray();
        Trace.WriteLine($"RecordingBrowse.Find exit: {found.Length} of {filtered.Length} filtered match the search");
        return found;
    }
}
