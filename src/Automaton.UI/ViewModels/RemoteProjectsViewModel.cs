using System.Collections.ObjectModel;
using System.Linq;
using Automaton.UI.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

public partial class RemoteProjectsViewModel : ViewModelBase
{
    private readonly ResettableObservableCollection<Project> _displayedProjects = [];
    private readonly Func<Project, Task<ChatThread?>> _createThreadAsync;
    private readonly Func<Project, Task<ChatThread?>>? _createHeadlessThreadAsync;
    private readonly Func<Project, ChatThread, Task> _openThreadAsync;

    public RemoteProjectsViewModel(
        Func<Project, Task<ChatThread?>> createThreadAsync,
        Func<Project, ChatThread, Task> openThreadAsync,
        Func<Project, Task<ChatThread?>>? createHeadlessThreadAsync = null)
    {
        _createThreadAsync = createThreadAsync;
        _openThreadAsync = openThreadAsync;
        _createHeadlessThreadAsync = createHeadlessThreadAsync;
        DisplayedProjects = new ReadOnlyObservableCollection<Project>(_displayedProjects);
    }

    [ObservableProperty]
    private ObservableCollection<Project> _projects = [];

    [ObservableProperty]
    private Project? _selectedProject;

    [ObservableProperty]
    private ChatThread? _selectedThread;

    [ObservableProperty]
    private bool _hasProjects;

    [ObservableProperty]
    private string _title = "Projects";

    [ObservableProperty]
    private string _subtitle = "Remote project threads";

    public ReadOnlyObservableCollection<Project> DisplayedProjects { get; }

    public bool CanAddProject => false;
    public bool CanRemoveProject => false;
    public bool CanRemoveThread => false;
    public bool CanAddThread => true;

    /// <summary>
    /// Offered whenever a create-headless callback was supplied. Deliberately optimistic:
    /// nothing in the topology says whether a given device can spawn hosts, and asking it is
    /// the only reliable answer, so a device that cannot simply reports the error and the
    /// thread runs on the device itself.
    /// </summary>
    public bool CanAddHeadlessThread => _createHeadlessThreadAsync != null;

    public event EventHandler<ProjectThreadSelectionEventArgs>? ThreadSelected;

    public void ShowProject(Project project, string deviceName)
    {
        Projects.Clear();
        Projects.Add(project);
        SelectedProject = project;
        SelectedThread = project.ActiveThread;
        HasProjects = Projects.Count > 0;
        Title = "Projects";
        Subtitle = $"Remote on {deviceName}";
        RefreshDisplayedProjects();
    }

    [RelayCommand]
    private Task AddProjectAsync()
    {
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task RemoveProjectAsync(Project? project)
    {
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task RemoveThreadAsync(ChatThread? thread)
    {
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task SelectProjectAndAddThreadAsync(Project? project)
    {
        if (project == null)
        {
            return;
        }

        SelectedProject = project;
        var createdThread = await _createThreadAsync(project);
        if (createdThread == null)
        {
            return;
        }

        project.Threads.Add(createdThread);
        project.ActiveThread = createdThread;
        project.LastModifiedAt = DateTime.UtcNow;
        SelectedThread = createdThread;
        ThreadSelected?.Invoke(this, new ProjectThreadSelectionEventArgs(project, createdThread));
    }

    [RelayCommand]
    private async Task SelectProjectAndAddHeadlessThreadAsync(Project? project)
    {
        if (project == null || _createHeadlessThreadAsync == null)
        {
            return;
        }

        SelectedProject = project;
        var createdThread = await _createHeadlessThreadAsync(project);
        if (createdThread == null)
        {
            return;
        }

        project.Threads.Add(createdThread);
        project.ActiveThread = createdThread;
        project.LastModifiedAt = DateTime.UtcNow;
        SelectedThread = createdThread;
        ThreadSelected?.Invoke(this, new ProjectThreadSelectionEventArgs(project, createdThread));
    }

    [RelayCommand]
    private void SelectThread(ChatThread? thread)
    {
        if (thread == null)
        {
            return;
        }

        var project = Projects.FirstOrDefault(candidate => candidate.Threads.Contains(thread));
        if (project == null)
        {
            return;
        }

        SelectedProject = project;
        SelectedThread = thread;
        project.ActiveThread = thread;
        ThreadSelected?.Invoke(this, new ProjectThreadSelectionEventArgs(project, thread));
    }

    partial void OnSelectedProjectChanged(Project? value)
    {
        RefreshDisplayedProjects();
    }

    private void RefreshDisplayedProjects()
    {
        var projectsToDisplay = SelectedProject != null && Projects.Contains(SelectedProject)
            ? [SelectedProject]
            : Projects.ToList();

        _displayedProjects.ReplaceAll(projectsToDisplay);
    }
}
