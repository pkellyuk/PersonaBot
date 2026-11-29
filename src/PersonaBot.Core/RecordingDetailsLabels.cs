namespace PersonaBot;

public enum RecordingKind { Screenshot, Video }
public enum RecordingCategory { Uncategorized, UiIssue, FunctionalIssue, ObservedError }

public enum RecordingIssueStatus { Open, InProgress, Closed }
public enum RecordingSort { Newest, Oldest, HighestPriority, LowestPriority, Category }
public enum RecordingIssueFilter { Any, Open, InProgress, Closed, NoStatus }

public static class RecordingDetailsLabels
{
    public static string Category(RecordingCategory category) => category switch
    {
        RecordingCategory.UiIssue => Loc.Text("UI Issue"),
        RecordingCategory.FunctionalIssue => Loc.Text("Functional Issue"),
        RecordingCategory.ObservedError => Loc.Text("Observed Error"),
        _ => Loc.Text("Uncategorized")
    };

    public static string Status(RecordingIssueStatus? status) => status switch
    {
        RecordingIssueStatus.Open => Loc.TextFor("issue status", "Open"),
        RecordingIssueStatus.InProgress => Loc.Text("In progress"),
        RecordingIssueStatus.Closed => Loc.Text("Closed"),
        _ => Loc.Text("No issue status")
    };
}
