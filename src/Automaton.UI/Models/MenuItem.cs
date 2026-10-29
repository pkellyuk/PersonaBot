using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Automaton.Core.Models;
using Automaton.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.Models;

public class ResettableObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }

        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
            System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>
/// Represents a menu item in the sidebar navigation
/// </summary>
public partial class MenuItemModel : ObservableObject
{
    public MenuItemModel(string label, Geometry iconPath, string viewType)
    {
        Label = label;
        IconPath = iconPath;
        ViewType = viewType;
    }

    [ObservableProperty]
    private string _label;

    public Geometry IconPath { get; }
    public string ViewType { get; }
    public ResettableObservableCollection<MenuItemModel> Children { get; } = [];

    private Project? _project;
    public Project? Project
    {
        get => _project;
        init
        {
            _project = value;
            OnPropertyChanged(nameof(Project));
            OnPropertyChanged(nameof(FolderPath));
            OnPropertyChanged(nameof(FolderName));
            OnPropertyChanged(nameof(HasProject));
            OnPropertyChanged(nameof(EffectiveViewType));
        }
    }

    public ChatThread? Thread { get; init; }

    public ConnectedDeviceInfo? Device { get; init; }

    public string? RemoteFolderPath { get; init; }

    public string? RemoteCommand { get; init; }

    public string? RemoteProjectId { get; init; }

    public string? RemoteThreadId { get; init; }

    /// <summary>
    /// For a Summaries node: the conversation whose compaction summaries it opens. The node
    /// deliberately carries no <see cref="Thread"/> - it sits under a chat but is not one,
    /// and everything that finds "the item for this thread" must keep finding the chat.
    /// </summary>
    public string? SummaryStateId { get; init; }

    /// <summary>For a Summaries node: the name of the conversation, for the page's heading.</summary>
    public string? SummaryTitle { get; init; }

    /// <summary>
    /// Gets the view type for this menu item, considering both the base ViewType 
    /// and any project-specific override.
    /// For project-specific items (Goals, Files, Tools), this returns "GoalsProject", etc.
    /// </summary>
    public string EffectiveViewType
    {
        get
        {
            if (Project != null && ViewType is "Goals" or "Files" or "Tools" or "Calendar")
            {
                return $"{ViewType}Project";
            }
            return ViewType;
        }
    }

    /// <summary>
    /// Gets the folder path from the associated project (for display in tree)
    /// </summary>
    public string FolderPath => Project?.FolderPath ?? RemoteFolderPath ?? string.Empty;

    /// <summary>
    /// Gets the last part of the folder path for display
    /// </summary>
    public string FolderName => string.IsNullOrEmpty(FolderPath) 
        ? string.Empty 
        : System.IO.Path.GetFileName(FolderPath.TrimEnd('\\', '/'));

    /// <summary>
    /// Gets whether this menu item has an associated project
    /// </summary>
    public bool HasProject => Project != null;

    public bool HasFolderContext => !string.IsNullOrWhiteSpace(FolderPath);

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isExpanded;

    private bool _navigationFilterActive;
    private bool _navigationFilterExpanded;
    private bool _isVisibleInNavigationFilter = true;

    public bool IsVisibleInNavigationFilter => _isVisibleInNavigationFilter;

    // Filtering has its own expansion state; it never writes the saved tree layout.
    public bool IsExpandedInNavigation
    {
        get => _navigationFilterActive ? _navigationFilterExpanded : IsExpanded;
        set
        {
            if (_navigationFilterActive)
            {
                SetProperty(ref _navigationFilterExpanded, value);
            }
            else
            {
                IsExpanded = value;
            }
        }
    }

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(IsExpandedInNavigation));

    public void SetNavigationFilter(bool active, bool visible, bool expanded)
    {
        var wasExpanded = IsExpandedInNavigation;
        _navigationFilterActive = active;
        _navigationFilterExpanded = expanded;
        if (_isVisibleInNavigationFilter != visible)
        {
            _isVisibleInNavigationFilter = visible;
            OnPropertyChanged(nameof(IsVisibleInNavigationFilter));
        }

        if (wasExpanded != IsExpandedInNavigation)
        {
            OnPropertyChanged(nameof(IsExpandedInNavigation));
        }
    }

    /// <summary>
    /// Indicates whether this chat session is currently processing a request.
    /// This is used to show a progress animation in the tree view.
    /// </summary>
    [ObservableProperty]
    private bool _isProcessing;

    /// <summary>True while this chat's context is being compacted: its spinner shows amber.</summary>
    [ObservableProperty]
    private bool _isCompacting;

    /// <summary>
    /// Sets the IsProcessing property. This method is used by the ViewModel to update
    /// the processing state for this menu item from outside the class.
    /// </summary>
    public void SetIsProcessing(
        bool isProcessing,
        [CallerMemberName] string callerMember = "",
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
    {
        var previous = IsProcessing;
        var caller = $"{System.IO.Path.GetFileNameWithoutExtension(callerFile)}.{callerMember}:{callerLine}";
        if (previous == isProcessing)
        {
            AutomatonDebug.Log($"[REMOTE_BUSY] MenuItem.SetIsProcessing: NO-CHANGE label='{Label}' viewType={ViewType} deviceId={Device?.DeviceId} remoteThreadId={RemoteThreadId} value={isProcessing} caller={caller}");
        }
        else
        {
            AutomatonDebug.Log($"[REMOTE_BUSY] MenuItem.SetIsProcessing: CHANGE label='{Label}' viewType={ViewType} deviceId={Device?.DeviceId} remoteThreadId={RemoteThreadId} {previous} -> {isProcessing} caller={caller}");
        }
        IsProcessing = isProcessing;
    }
}
