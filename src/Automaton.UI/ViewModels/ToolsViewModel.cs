using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Automaton.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Represents a custom tool configuration in the project tools view
/// </summary>
public class ProjectTool
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string ToolType { get; set; } = "Custom"; // Custom, Shell, etc.
    public string Configuration { get; set; } = "{}"; // JSON configuration
    public bool IsEnabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// ViewModel for the per-project Tools view.
/// All data is stored in the centralized SQLite database at %USERPROFILE%\.automaton\config.db
/// </summary>
public partial class ToolsViewModel : ViewModelBase
{
    private string? _workingDirectory;
    private string? _projectId;

    [ObservableProperty]
    private ObservableCollection<ProjectTool> _tools = new();

    [ObservableProperty]
    private ProjectTool? _selectedTool;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private int _totalTools;

    /// <summary>
    /// Gets the project ID this ToolsViewModel is associated with.
    /// </summary>
    public string? ProjectId
    {
        get => _projectId;
        set
        {
            if (SetProperty(ref _projectId, value))
            {
                // Reload tools when project changes
                if (_workingDirectory != null && _projectId != null)
                {
                    _ = LoadToolsAsync();
                }
            }
        }
    }

    /// <summary>
    /// Gets the project name if this is a project-specific view
    /// </summary>
    public string? ProjectName { get; private set; }

    public ICommand RefreshCommand { get; }
    public ICommand AddToolCommand { get; }
    public ICommand DeleteToolCommand { get; }
    public ICommand ToggleToolCommand { get; }
    public ICommand SaveToolCommand { get; }

    public ToolsViewModel()
    {
        // Design-time constructor
        RefreshCommand = new AsyncRelayCommand(LoadDesignTimeData);
        AddToolCommand = new AsyncRelayCommand(AddToolAsync);
        DeleteToolCommand = new AsyncRelayCommand<ProjectTool>(DeleteToolAsync);
        ToggleToolCommand = new RelayCommand<ProjectTool>(ToggleTool);
        SaveToolCommand = new AsyncRelayCommand<ProjectTool>(SaveToolAsync);
    }

    /// <summary>
    /// Initialize for project-specific tools
    /// </summary>
    public async Task InitializeForProjectAsync(string workingDirectory, string projectId, string projectName)
    {
        _workingDirectory = workingDirectory;
        _projectId = projectId;
        ProjectName = projectName;
        await LoadToolsAsync();
    }

    private Task LoadToolsAsync()
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrEmpty(_projectId))
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => LoadDesignTimeData());
                return;
            }

            IsLoading = true;
            HasError = false;
            ErrorMessage = string.Empty;

            try
            {
                var db = ConfigDatabase.Instance;
                var rows = db.GetProjectTools(_projectId);

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    Tools.Clear();
                    foreach (var row in rows)
                    {
                        var tool = new ProjectTool
                        {
                            Id = row["Id"] as string ?? Guid.NewGuid().ToString(),
                            Name = row["Name"] as string ?? "",
                            Description = row["Description"] as string ?? "",
                            ToolType = row["ToolType"] as string ?? "Custom",
                            Configuration = row["Configuration"] as string ?? "{}",
                            IsEnabled = (row["IsEnabled"] as long? ?? 1) == 1,
                            CreatedAt = DateTime.TryParse(row["CreatedAt"] as string, out var created) ? created : DateTime.UtcNow,
                            UpdatedAt = DateTime.TryParse(row["UpdatedAt"] as string, out var updated) ? updated : DateTime.UtcNow
                        };
                        Tools.Add(tool);
                    }
                    TotalTools = Tools.Count;
                    IsLoading = false;
                });
            }
            catch (Exception ex)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    HasError = true;
                    ErrorMessage = $"Failed to load tools: {ex.Message}";
                    IsLoading = false;
                });
            }
        });
    }

    private Task SaveToolsAsync()
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrEmpty(_projectId)) return;

            try
            {
                var db = ConfigDatabase.Instance;
                
                // Get existing tool IDs for this project
                var existingIds = db.GetProjectTools(_projectId)
                    .Select(r => r["Id"] as string)
                    .Where(id => !string.IsNullOrEmpty(id))
                    .ToHashSet();

                var newIds = Tools.Select(t => t.Id).ToHashSet();

                // Delete tools that are no longer present
                foreach (var oldId in existingIds.Except(newIds))
                {
                    if (!string.IsNullOrEmpty(oldId))
                        db.DeleteProjectTool(oldId);
                }

                // Save each tool
                foreach (var tool in Tools)
                {
                    db.SaveProjectTool(tool.Id, _projectId, tool.Name, tool.Description, tool.ToolType, tool.Configuration, tool.IsEnabled, tool.CreatedAt);
                }
            }
            catch (Exception ex)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    HasError = true;
                    ErrorMessage = $"Failed to save tools: {ex.Message}";
                });
            }
        });
    }

    private Task AddToolAsync()
    {
        var newTool = new ProjectTool
        {
            Id = Guid.NewGuid().ToString(),
            Name = "New Tool",
            Description = "Tool description",
            ToolType = "Custom",
            Configuration = "{}",
            IsEnabled = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        Tools.Add(newTool);
        SelectedTool = newTool;
        TotalTools = Tools.Count;

        return SaveToolsAsync();
    }

    private async Task DeleteToolAsync(ProjectTool? tool)
    {
        if (tool == null || string.IsNullOrEmpty(_projectId)) return;

        try
        {
            var db = ConfigDatabase.Instance;
            db.DeleteProjectTool(tool.Id);
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorMessage = $"Failed to delete tool: {ex.Message}";
            return;
        }

        Tools.Remove(tool);
        if (SelectedTool == tool)
        {
            SelectedTool = Tools.FirstOrDefault();
        }
        TotalTools = Tools.Count;
    }

    private async void ToggleTool(ProjectTool? tool)
    {
        if (tool == null) return;

        tool.IsEnabled = !tool.IsEnabled;
        tool.UpdatedAt = DateTime.UtcNow;

        await SaveToolsAsync();
    }

    private async Task SaveToolAsync(ProjectTool? tool)
    {
        if (tool == null) return;

        tool.UpdatedAt = DateTime.UtcNow;

        // Update the tool in the collection if it exists
        var index = Tools.ToList().FindIndex(t => t.Id == tool.Id);
        if (index >= 0)
        {
            Tools[index] = tool;
        }

        await SaveToolsAsync();
    }

    private Task LoadDesignTimeData()
    {
        // Sample data for design-time
        Tools.Clear();
        Tools.Add(new ProjectTool
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Build Tool",
            Description = "Custom build script",
            ToolType = "Shell",
            Configuration = "{\"command\": \"dotnet build\"}",
            IsEnabled = true,
            CreatedAt = DateTime.UtcNow.AddDays(-5),
            UpdatedAt = DateTime.UtcNow
        });

        Tools.Add(new ProjectTool
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Deploy Script",
            Description = "Deployment automation",
            ToolType = "Custom",
            Configuration = "{}",
            IsEnabled = false,
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            UpdatedAt = DateTime.UtcNow
        });

        SelectedTool = Tools.FirstOrDefault();
        TotalTools = Tools.Count;

        return Task.CompletedTask;
    }
}
