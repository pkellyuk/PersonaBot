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

    /// <summary>
    /// Songs a generate_music result names (its <c>song:</c> lines). The chat message holding this
    /// entry shows a player row for each, whether the result arrived live or was reloaded.
    /// </summary>
    public IReadOnlyList<string> SongPaths { get; init; } = [];

    /// <summary>
    /// Images a generate_image or image_control result names (its <c>image:</c> lines). The chat
    /// message holding this entry shows them, whether the result arrived live or was reloaded.
    /// </summary>
    public IReadOnlyList<string> ImagePaths { get; init; } = [];
}
