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
/// Represents a file entry in the project files view
/// </summary>
public class ProjectFile
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// ViewModel for the per-project Files view.
/// All data is stored in the centralized SQLite database at %USERPROFILE%\.automaton\config.db
/// </summary>
public partial class FilesViewModel : ViewModelBase
{
    private string? _workingDirectory;
    private string? _projectId;

    [ObservableProperty]
    private ObservableCollection<ProjectFile> _files = new();

    [ObservableProperty]
    private ProjectFile? _selectedFile;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private int _totalFiles;

    /// <summary>
    /// Gets the project ID this FilesViewModel is associated with.
    /// </summary>
    public string? ProjectId
    {
        get => _projectId;
        set
        {
            if (SetProperty(ref _projectId, value))
            {
                // Reload files when project changes
                if (_workingDirectory != null && _projectId != null)
                {
                    _ = LoadFilesAsync();
                }
            }
        }
    }

    /// <summary>
    /// Gets the project name if this is a project-specific view
    /// </summary>
    public string? ProjectName { get; private set; }

    public ICommand RefreshCommand { get; }
    public ICommand AddFileCommand { get; }
    public ICommand DeleteFileCommand { get; }
    public ICommand SaveFileCommand { get; }

    public FilesViewModel()
    {
        // Design-time constructor
        RefreshCommand = new AsyncRelayCommand(LoadDesignTimeData);
        AddFileCommand = new AsyncRelayCommand(AddFileAsync);
        DeleteFileCommand = new AsyncRelayCommand<ProjectFile>(DeleteFileAsync);
        SaveFileCommand = new AsyncRelayCommand<ProjectFile>(SaveFileAsync);
    }

    /// <summary>
    /// Initialize for project-specific files
    /// </summary>
    public async Task InitializeForProjectAsync(string workingDirectory, string projectId, string projectName)
    {
        _workingDirectory = workingDirectory;
        _projectId = projectId;
        ProjectName = projectName;
        await LoadFilesAsync();
    }

    private async Task LoadFilesAsync()
    {
        if (string.IsNullOrEmpty(_projectId))
        {
            await LoadDesignTimeData();
            return;
        }

        IsLoading = true;
        HasError = false;
        ErrorMessage = string.Empty;

        try
        {
            var db = ConfigDatabase.Instance;
            var rows = db.GetProjectFiles(_projectId);

            Files.Clear();
            foreach (var row in rows)
            {
                var file = new ProjectFile
                {
                    Id = row["Id"] as string ?? Guid.NewGuid().ToString(),
                    Name = row["Name"] as string ?? "",
                    Content = row["Content"] as string ?? "",
                    Description = row["Description"] as string,
                    CreatedAt = DateTime.TryParse(row["CreatedAt"] as string, out var created) ? created : DateTime.UtcNow,
                    UpdatedAt = DateTime.TryParse(row["UpdatedAt"] as string, out var updated) ? updated : DateTime.UtcNow
                };
                Files.Add(file);
            }
            TotalFiles = Files.Count;
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorMessage = $"Failed to load files: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private Task SaveFilesAsync()
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrEmpty(_projectId)) return;

            try
            {
                var db = ConfigDatabase.Instance;
                
                // Get existing file IDs for this project
                var existingIds = db.GetProjectFiles(_projectId)
                    .Select(r => r["Id"] as string)
                    .Where(id => !string.IsNullOrEmpty(id))
                    .ToHashSet();

                var newIds = Files.Select(f => f.Id).ToHashSet();

                // Delete files that are no longer present
                foreach (var oldId in existingIds.Except(newIds))
                {
                    if (!string.IsNullOrEmpty(oldId))
                        db.DeleteProjectFile(oldId);
                }

                // Save each file
                foreach (var file in Files)
                {
                    db.SaveProjectFile(file.Id, _projectId, file.Name, file.Content, file.Description, file.CreatedAt);
                }
            }
            catch (Exception ex)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    HasError = true;
                    ErrorMessage = $"Failed to save files: {ex.Message}";
                });
            }
        });
    }

    private Task AddFileAsync()
    {
        var newFile = new ProjectFile
        {
            Id = Guid.NewGuid().ToString(),
            Name = "New File",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        Files.Insert(0, newFile);
        SelectedFile = newFile;
        TotalFiles = Files.Count;

        return SaveFilesAsync();
    }

    private async Task DeleteFileAsync(ProjectFile? file)
    {
        if (file == null || string.IsNullOrEmpty(_projectId)) return;

        try
        {
            var db = ConfigDatabase.Instance;
            db.DeleteProjectFile(file.Id);
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorMessage = $"Failed to delete file: {ex.Message}";
            return;
        }

        Files.Remove(file);
        if (SelectedFile == file)
        {
            SelectedFile = Files.FirstOrDefault();
        }
        TotalFiles = Files.Count;
    }

    private async Task SaveFileAsync(ProjectFile? file)
    {
        if (file == null) return;

        file.UpdatedAt = DateTime.UtcNow;

        // Update the file in the collection
        var index = Files.ToList().FindIndex(f => f.Id == file.Id);
        if (index >= 0)
        {
            Files[index] = file;
        }

        await SaveFilesAsync();
    }

    private Task LoadDesignTimeData()
    {
        // Sample data for design-time
        Files.Clear();
        Files.Add(new ProjectFile
        {
            Id = Guid.NewGuid().ToString(),
            Name = "README.md",
            Description = "Project documentation",
            Content = "# Project Name\n\nProject description here.",
            CreatedAt = DateTime.UtcNow.AddDays(-5),
            UpdatedAt = DateTime.UtcNow.AddDays(-1)
        });

        Files.Add(new ProjectFile
        {
            Id = Guid.NewGuid().ToString(),
            Name = "notes.txt",
            Description = "Development notes",
            Content = "Development notes and reminders...",
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            UpdatedAt = DateTime.UtcNow
        });

        SelectedFile = Files.FirstOrDefault();
        TotalFiles = Files.Count;

        return Task.CompletedTask;
    }
}
