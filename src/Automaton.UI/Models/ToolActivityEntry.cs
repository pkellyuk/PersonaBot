using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.Models;

public partial class ToolActivityEntry : ObservableObject
{
    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _details = string.Empty;

    [ObservableProperty]
    private bool _isExpanded;

    /// <summary>
    /// The tool name (e.g. "shell", "read", "glob").
    /// </summary>
    [ObservableProperty]
    private string _toolName = string.Empty;

    /// <summary>
    /// True when this entry represents a tool call request (as opposed to a result).
    /// </summary>
    [ObservableProperty]
    private bool _isCall;
}
