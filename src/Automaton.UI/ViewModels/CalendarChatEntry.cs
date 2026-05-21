namespace Automaton.UI.ViewModels;

/// <summary>
/// A single read-only line in a task/watch chat transcript rendered inside the Calendar view.
/// </summary>
public class CalendarChatEntry
{
    public string RoleLabel { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;

    public bool IsUser { get; set; }

    public bool IsAssistant { get; set; }

    public bool IsTool { get; set; }

    public bool IsSystem { get; set; }
}
