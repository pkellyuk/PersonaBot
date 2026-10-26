using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// ViewModel for the Projects view - manages project folders and chat threads
/// </summary>
public partial class ProjectsViewModel : ViewModelBase
{
    private readonly string _workingDirectory;
    private readonly IExternalStorageAccessService? _externalStorageAccessService;
    private readonly SemaphoreSlim _persistenceGate = new(1, 1);
    private readonly ResettableObservableCollection<Project> _displayedProjects = [];
    private Window? _window;
    private Control? _control;
    private Task? _initializeTask;

    [ObservableProperty]
    private ObservableCollection<Project> _projects = new();

    [ObservableProperty]
    private Project? _selectedProject;

    [ObservableProperty]
    private ChatThread? _selectedThread;

    [ObservableProperty]
    private bool _hasProjects;

    [ObservableProperty]
    private string _title = "Projects";

    [ObservableProperty]
    private string _subtitle = "Manage your project folders and chat threads";

    public virtual bool CanAddProject => true;
    public virtual bool CanRemoveProject => true;
    public virtual bool CanRemoveThread => true;
    public virtual bool CanAddThread => true;

    /// <summary>
    /// Whether this head can run threads in a separate host process. Set by the owner
    /// rather than assumed, because only a head that can spawn processes supplies a
    /// supervisor - the Android app does not, and hides the affordance instead of
    /// offering something that would fail. See XPSEP.md.
    /// </summary>
    [ObservableProperty]
    private bool _canAddHeadlessThread;

    /// <summary>
    /// Gets the projects to display in the view.
    /// When a specific project is selected (e.g., from sidebar), only that project is shown.
    /// When no project is selected, all projects are shown.
    /// </summary>
    public ReadOnlyObservableCollection<Project> DisplayedProjects { get; }

    // Event for when a thread is selected
    public event EventHandler<ProjectThreadSelectionEventArgs>? ThreadSelected;

    public ProjectsViewModel(string workingDirectory, IExternalStorageAccessService? externalStorageAccessService = null)
    {
        _workingDirectory = workingDirectory;
        _externalStorageAccessService = externalStorageAccessService;
        DisplayedProjects = new ReadOnlyObservableCollection<Project>(_displayedProjects);
        Projects.CollectionChanged += OnProjectsCollectionChanged;
        RefreshDisplayedProjects();
        UpdateHasProjects();
    }

    public void SetWindow(Window window)
    {
        _window = window;
    }

    /// <summary>
    /// Set a control reference for folder picker support on mobile platforms.
    /// This allows getting the StorageProvider via TopLevel.GetTopLevel().
    /// </summary>
    public void SetControl(Control? control)
    {
        _control = control;
    }

    /// <summary>
    /// Gets the appropriate storage provider for folder picker.
    /// Returns the Window's provider if available, otherwise tries to get from the control via TopLevel.
    /// </summary>
    private IStorageProvider? GetStorageProvider()
    {
        Console.WriteLine("[ProjectsViewModel] GetStorageProvider called");
        Console.WriteLine($"[ProjectsViewModel] _window is null: {_window == null}");
        Console.WriteLine($"[ProjectsViewModel] _control is null: {_control == null}");

        if (_window != null)
        {
            Console.WriteLine("[ProjectsViewModel] Using Window's StorageProvider");
            return _window.StorageProvider;
        }

        if (_control != null)
        {
            Console.WriteLine("[ProjectsViewModel] Trying to get TopLevel from control");
            var topLevel = TopLevel.GetTopLevel(_control);
            Console.WriteLine($"[ProjectsViewModel] TopLevel is null: {topLevel == null}");
            if (topLevel != null)
            {
                Console.WriteLine($"[ProjectsViewModel] TopLevel type: {topLevel.GetType().Name}");
                Console.WriteLine($"[ProjectsViewModel] TopLevel has StorageProvider: {topLevel.StorageProvider != null}");
                return topLevel.StorageProvider;
            }

            // Try finding Window ancestor directly
            var windowAncestor = _control.FindAncestorOfType<Window>();
            if (windowAncestor != null)
            {
                Console.WriteLine("[ProjectsViewModel] Found Window ancestor via FindAncestorOfType");
                return windowAncestor.StorageProvider;
            }
        }

        Console.WriteLine("[ProjectsViewModel] No storage provider available");

        // Fallback: try Application.Current
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Console.WriteLine("[ProjectsViewModel] Trying Application.Current desktop.MainWindow");
            var mainWindow = desktop.MainWindow;
            if (mainWindow != null)
            {
                Console.WriteLine("[ProjectsViewModel] Using Application.Current.MainWindow");
                return mainWindow.StorageProvider;
            }
        }

        return null;
    }

    public Task PersistAsync()
    {
        return SaveProjectsAsync();
    }

    /// <summary>
    /// Initialize the ProjectsViewModel - load saved projects from SQLite
    /// </summary>
    public async Task InitializeAsync()
    {
        _initializeTask ??= LoadProjectsFromDatabaseAsync();
        await _initializeTask;
    }

    /// <summary>
    /// Forces the project tree to be re-read from persistence.
    /// </summary>
    public async Task ReloadAsync()
    {
        var reloadTask = LoadProjectsFromDatabaseAsync();
        _initializeTask = reloadTask;
        await reloadTask;
    }

    /// <summary>
    /// Load projects from SQLite database
    /// </summary>
    private async Task LoadProjectsFromDatabaseAsync()
    {
        await _persistenceGate.WaitAsync();
        try
        {
            var loadedProjects = await Task.Run(LoadProjectsFromDatabaseCore);

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                var selectedProjectId = SelectedProject?.Id;

                Projects.Clear();
                foreach (var project in loadedProjects)
                {
                    Projects.Add(project);
                }

                SelectedProject = selectedProjectId == null
                    ? null
                    : Projects.FirstOrDefault(project => string.Equals(project.Id, selectedProjectId, StringComparison.OrdinalIgnoreCase));

                if (SelectedProject != null && !Projects.Contains(SelectedProject))
                {
                    SelectedProject = null;
                }

                RefreshDisplayedProjects();
                UpdateHasProjects();
            });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ProjectsViewModel] Error loading projects from database: {ex.Message}");
        }
        finally
        {
            _persistenceGate.Release();
        }
    }

    private List<Project> LoadProjectsFromDatabaseCore()
    {
        var db = ConfigDatabase.Instance;
        var projectRows = db.GetAllProjects();
        var loadedProjects = new List<Project>();
        var seenProjectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenProjectPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in projectRows)
        {
            var projectId = row["Id"] as string;
            var projectName = row["Name"] as string;
            var projectPath = row["Path"] as string;

            if (string.IsNullOrEmpty(projectId) || string.IsNullOrEmpty(projectPath))
            {
                continue;
            }

            if (!seenProjectIds.Add(projectId))
            {
                AutomatonDebug.Log($"[ProjectsViewModel] Skipping duplicate project id during load: {projectId}");
                continue;
            }

            var projectPathKey = NormalizePathKey(projectPath);
            if (!seenProjectPaths.Add(projectPathKey))
            {
                AutomatonDebug.Log($"[ProjectsViewModel] Skipping duplicate project path during load: {projectPath}");
                continue;
            }

            var project = new Project
            {
                Id = projectId,
                Name = projectName ?? Path.GetFileName(projectPath) ?? "Unknown",
                FolderPath = projectPath,
                Threads = new ObservableCollection<ChatThread>()
            };

            var threadRows = db.GetThreadsForProject(projectId);
            var seenThreadIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (threadRows.Count > 0)
            {
                foreach (var threadRow in threadRows)
                {
                    var threadId = threadRow["Id"] as string;
                    if (string.IsNullOrEmpty(threadId))
                    {
                        continue;
                    }

                    // An archived chat stays in the table but out of the tree; SaveProjectsAsync
                    // knows to leave its row alone even though the tree does not hold it.
                    if (ConfigDatabase.IsThreadRowArchived(threadRow))
                    {
                        AutomatonDebug.Log($"[ProjectsViewModel] Leaving archived thread {threadId} ('{threadRow["Name"] as string}') out of the tree");
                        continue;
                    }

                    if (!seenThreadIds.Add(threadId))
                    {
                        AutomatonDebug.Log($"[ProjectsViewModel] Skipping duplicate thread id during load: {threadId}");
                        continue;
                    }

                    project.Threads.Add(ThreadFromRow(threadRow, projectId, threadId));
                }
            }
            else
            {
                var threadId = Guid.NewGuid().ToString();
                var thread = ChatThread.CreateNew(CreateThreadStateFilePath(projectId, threadId));
                thread.Id = threadId;
                project.Threads.Add(thread);

                db.SaveThread(thread.Id, project.Id, thread.Name, thread.StateFilePath, thread.IsAutomationEnabled, thread.CreatedAt, thread.LastModifiedAt);
            }

            if (project.Threads.Count > 0)
            {
                project.ActiveThread = project.Threads[0];
            }

            NormalizeProject(project);
            loadedProjects.Add(project);
        }

        return loadedProjects;
    }

    private static ChatThread ThreadFromRow(Dictionary<string, object?> threadRow, string projectId, string threadId)
    {
        var threadName = threadRow["Name"] as string;
        var stateFilePath = threadRow["StateFilePath"] as string;
        var isAutomationEnabled = threadRow["IsAutomationEnabled"] != null && Convert.ToInt32(threadRow["IsAutomationEnabled"]) == 1;
        var isDreamEnabled = threadRow.TryGetValue("IsDreamEnabled", out var dreamValue) && dreamValue != null && Convert.ToInt32(dreamValue) == 1;
        var createdAt = DateTime.TryParse(threadRow["CreatedAt"] as string, out var ca) ? ca : DateTime.UtcNow;
        var lastModifiedAt = DateTime.TryParse(threadRow["LastModifiedAt"] as string, out var lma) ? lma : DateTime.UtcNow;

        return new ChatThread
        {
            Id = threadId,
            Name = threadName ?? "New Chat",
            StateFilePath = stateFilePath ?? CreateThreadStateFilePath(projectId, threadId),
            IsAutomationEnabled = isAutomationEnabled,
            IsDreamEnabled = isDreamEnabled,
            CreatedAt = createdAt,
            LastModifiedAt = lastModifiedAt
        };
    }

    /// <summary>
    /// Reads one chat back from the database, for one that has just been restored
    /// from the archive and so is in the table but not yet in the tree. Null when
    /// the row is missing or still archived.
    /// </summary>
    public static ChatThread? ReadThreadFromDatabase(string threadId)
    {
        AutomatonDebug.Log($"[ProjectsViewModel] ReadThreadFromDatabase: Entry - threadId={threadId}");

        if (string.IsNullOrWhiteSpace(threadId))
        {
            AutomatonDebug.Log("[ProjectsViewModel] ReadThreadFromDatabase: Exit - empty id");
            return null;
        }

        var row = ConfigDatabase.Instance.GetThread(threadId);
        if (row == null || ConfigDatabase.IsThreadRowArchived(row))
        {
            AutomatonDebug.Log($"[ProjectsViewModel] ReadThreadFromDatabase: Exit - found={row != null}, still archived={row != null}");
            return null;
        }

        var thread = ThreadFromRow(row, row["ProjectId"] as string ?? string.Empty, threadId);
        AutomatonDebug.Log($"[ProjectsViewModel] ReadThreadFromDatabase: Exit - '{thread.Name}'");
        return thread;
    }

    /// <summary>
    /// Migrate thread state from legacy JSON file if it exists
    /// </summary>
    private void MigrateThreadStateIfNeeded(Project project)
    {
        // Thread state files are still stored in project folders (for backwards compatibility)
        // This method can be used for future migration if needed
    }

    /// <summary>
    /// Save projects to SQLite database
    /// </summary>
    private async Task SaveProjectsAsync()
    {
        await _persistenceGate.WaitAsync();
        try
        {
            List<ProjectPersistenceSnapshot> projectSnapshots = [];
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                projectSnapshots = CaptureProjectsForPersistence();
            });

            await Task.Run(() =>
            {
                var db = ConfigDatabase.Instance;

                var existingIds = db.GetAllProjects()
                    .Select(row => row["Id"] as string)
                    .Where(id => !string.IsNullOrEmpty(id))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var newIds = projectSnapshots.Select(project => project.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var oldId in existingIds.Except(newIds))
                {
                    if (!string.IsNullOrEmpty(oldId))
                    {
                        db.DeleteProject(oldId);
                    }
                }

                foreach (var project in projectSnapshots)
                {
                    db.SaveProject(project.Id, project.Name, project.FolderPath);

                    // Archived rows are absent from the tree by design, so their absence here
                    // is not a deletion. Without this filter every save would destroy them.
                    var existingThreadIds = db.GetThreadsForProject(project.Id)
                        .Where(row => !ConfigDatabase.IsThreadRowArchived(row))
                        .Select(row => row["Id"] as string)
                        .Where(id => !string.IsNullOrEmpty(id))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    var newThreadIds = project.Threads.Select(thread => thread.Id)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    foreach (var oldThreadId in existingThreadIds.Except(newThreadIds))
                    {
                        if (!string.IsNullOrEmpty(oldThreadId))
                        {
                            db.DeleteThread(oldThreadId);
                        }
                    }

                    foreach (var thread in project.Threads)
                    {
                        db.SaveThread(
                            thread.Id,
                            project.Id,
                            thread.Name,
                            thread.StateFilePath,
                            thread.IsAutomationEnabled,
                            thread.CreatedAt,
                            thread.LastModifiedAt,
                            thread.IsDreamEnabled);
                    }
                }
            });

            SystemEvents.RaiseProjectTreeChanged();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ProjectsViewModel] Error saving projects to database: {ex.Message}");
        }
        finally
        {
            _persistenceGate.Release();
        }
    }

    /// <summary>
    /// Add a new project by selecting a folder
    /// </summary>
    [RelayCommand]
    private async Task AddProjectAsync()
    {
        Console.WriteLine("[ProjectsViewModel] AddProjectAsync ENTER");
        if (_externalStorageAccessService != null)
        {
            try
            {
                await _externalStorageAccessService.EnsureDownloadFolderAccessAsync();
            }
            catch (Exception ex)
            {
                AppErrorReporter.Report(
                    "Android Storage Access",
                    ex,
                    "The app could not obtain access to shared storage before opening the folder picker.");
                Console.WriteLine("[ProjectsViewModel] AddProjectAsync EXCEPTION in EnsureDownloadFolderAccessAsync");
                return;
            }
        }

        var storageProvider = GetStorageProvider();
        if (storageProvider == null)
        {
            AutomatonDebug.Log("[ProjectsViewModel] No storage provider available, cannot show folder dialog");
            return;
        }

        // Use zenity as fallback for folder selection on Linux when native picker fails to appear.
        // FallbackStorageProvider.OpenFolderPickerAsync hangs on some Linux configurations (e.g., Chrome Remote Desktop).
        if (OperatingSystem.IsLinux() && storageProvider.GetType().Name == "FallbackStorageProvider")
        {
            var folderPath = await GetFolderPathViaZenityAsync();
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return;
            }

            if (Projects.Any(project => string.Equals(NormalizePathKey(project.FolderPath), NormalizePathKey(folderPath), StringComparison.OrdinalIgnoreCase)))
            {
                AutomatonDebug.Log($"[ProjectsViewModel] Project already exists: {folderPath}");
                return;
            }

            var projectId = Guid.NewGuid().ToString();
            var initialThreadId = Guid.NewGuid().ToString();
            var project = Project.FromFolder(folderPath, CreateThreadStateFilePath(projectId, initialThreadId));
            project.Id = projectId;
            project.Threads[0].Id = initialThreadId;
            Projects.Add(project);
            SelectedProject = project;
            UpdateHasProjects();
            await SaveProjectsAsync();
            AutomatonDebug.Log($"[ProjectsViewModel] Added project: {project.Name} at {folderPath}");
            return;
        }

        var result = await storageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Project Folder",
            AllowMultiple = false
        });

        if (result.Count > 0)
        {
            var folderPath = ResolveFolderPath(result[0]);
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                AutomatonDebug.Log("[ProjectsViewModel] Selected folder does not expose a usable local filesystem path on this platform.");
                return;
            }

            if (Projects.Any(project => string.Equals(NormalizePathKey(project.FolderPath), NormalizePathKey(folderPath), StringComparison.OrdinalIgnoreCase)))
            {
                AutomatonDebug.Log($"[ProjectsViewModel] Project already exists: {folderPath}");
                return;
            }

            var projectId = Guid.NewGuid().ToString();
            var initialThreadId = Guid.NewGuid().ToString();
            var project = Project.FromFolder(folderPath, CreateThreadStateFilePath(projectId, initialThreadId));
            project.Id = projectId;
            project.Threads[0].Id = initialThreadId;
            Projects.Add(project);
            SelectedProject = project;
            UpdateHasProjects();

            await SaveProjectsAsync();

            AutomatonDebug.Log($"[ProjectsViewModel] Added project: {project.Name} at {folderPath}");
        }
    }

    /// <summary>
    /// Fallback folder picker using zenity on Linux when the native picker fails to appear.
    /// </summary>
    private async Task<string?> GetFolderPathViaZenityAsync()
    {
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "zenity",
                Arguments = "--file-selection --directory --title=\"Select Project Folder\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            // Copy environment variables for DISPLAY and XAUTHORITY
            var env = Environment.GetEnvironmentVariables();
            foreach (System.Collections.DictionaryEntry var in env)
            {
                if (var.Key is string key && (key == "DISPLAY" || key == "XAUTHORITY" || key == "GDK_BACKEND"))
                {
                    startInfo.Environment[key] = var.Value?.ToString() ?? "";
                }
            }

            using var process = System.Diagnostics.Process.Start(startInfo);
            if (process == null)
            {
                AutomatonDebug.LogError("[ProjectsViewModel] Zenity process failed to start");
                return null;
            }

            var output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();

            var path = output.Trim();
            AutomatonDebug.Log($"[ProjectsViewModel] Zenity output: {path}, exit code: {process.ExitCode}");
            return process.ExitCode == 0 && !string.IsNullOrWhiteSpace(path) ? path : null;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ProjectsViewModel] Zenity exception: {ex.Message}");
            return null;
        }
    }

    private static string? ResolveFolderPath(IStorageFolder folder)
    {
        try
        {
            var localPath = folder.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(localPath))
            {
                return localPath;
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError("Exception in ResolveFolderPath(): " + ex.Message + ex.InnerException + ex.StackTrace);
        }

        var rawPath = folder.Path.LocalPath;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        // Android Storage Access Framework can surface tree/document identifiers
        // as pseudo-paths like /tree/primary:Dev/Website. Those are not usable as
        // real working directories for filesystem-backed tool calls.
        if (rawPath.StartsWith("/tree/", StringComparison.OrdinalIgnoreCase) ||
            rawPath.StartsWith("/document/", StringComparison.OrdinalIgnoreCase))
        {
            var translatedPath = TryTranslateAndroidTreePath(rawPath);
            if (!string.IsNullOrWhiteSpace(translatedPath))
            {
                return translatedPath;
            }

            return null;
        }

        return rawPath;
    }

    private static string? TryTranslateAndroidTreePath(string rawPath)
    {
        var marker = rawPath.StartsWith("/tree/", StringComparison.OrdinalIgnoreCase)
            ? "/tree/"
            : rawPath.StartsWith("/document/", StringComparison.OrdinalIgnoreCase)
                ? "/document/"
                : null;

        if (marker == null)
        {
            return null;
        }

        var encoded = rawPath[marker.Length..].Trim('/');
        if (string.IsNullOrWhiteSpace(encoded))
        {
            return null;
        }

        encoded = Uri.UnescapeDataString(encoded);

        if (encoded.StartsWith("primary:", StringComparison.OrdinalIgnoreCase))
        {
            var relative = encoded["primary:".Length..].Replace('/', Path.DirectorySeparatorChar);
            relative = relative.Replace('\\', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            var translated = Path.Combine("/storage/emulated/0", relative);
            return Directory.Exists(translated) ? translated : null;
        }

        if (encoded.StartsWith("raw:", StringComparison.OrdinalIgnoreCase))
        {
            var translated = encoded["raw:".Length..];
            return Directory.Exists(translated) ? translated : null;
        }

        return null;
    }

    /// <summary>
    /// Add a new thread to the selected project
    /// </summary>
    [RelayCommand]
    private async Task AddThreadAsync()
    {
        if (SelectedProject == null) return;

        var threadId = Guid.NewGuid().ToString();
        var thread = SelectedProject.AddThread(CreateThreadStateFilePath(SelectedProject.Id, threadId));
        thread.Id = threadId;
        SelectedThread = thread;
        SelectedProject.LastModifiedAt = DateTime.UtcNow;

        await SaveProjectsAsync();

        AutomatonDebug.Log($"[ProjectsViewModel] Added thread: {thread.Name} to project: {SelectedProject.Name}");
    }

    /// <summary>
    /// Makes a chat for another device (a phone's New chat, XADVPS.md §2.2): in the project whose folder
    /// is <paramref name="folderPath"/>, creating the folder and the project the first time, under
    /// <paramref name="threadName"/>. Goes through this tree rather than straight to the database,
    /// because the next save deletes every row the tree does not hold. The desk's selection is left
    /// where it is: someone may be working there.
    /// </summary>
    /// <returns>The new chat's project and thread.</returns>
    public async Task<(Project Project, ChatThread Thread)> CreateChatInFolderAsync(string folderPath, string threadName)
    {
        AutomatonDebug.Log($"[ProjectsViewModel] CreateChatInFolderAsync: Entry - folder='{folderPath}', name='{threadName}'");

        if (string.IsNullOrWhiteSpace(folderPath))
        {
            throw new ArgumentException("A folder is required.", nameof(folderPath));
        }

        if (string.IsNullOrWhiteSpace(threadName))
        {
            throw new ArgumentException("A name is required.", nameof(threadName));
        }

        // Loaded first, so the project is found rather than made twice.
        await InitializeAsync();
        Directory.CreateDirectory(folderPath);

        var result = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            var key = NormalizePathKey(folderPath);
            var project = Projects.FirstOrDefault(candidate =>
                string.Equals(NormalizePathKey(candidate.FolderPath), key, StringComparison.OrdinalIgnoreCase));

            ChatThread thread;
            if (project == null)
            {
                // A new project comes with a first chat of its own; that one becomes this chat.
                var projectId = Guid.NewGuid().ToString();
                var threadId = Guid.NewGuid().ToString();
                project = Project.FromFolder(folderPath, CreateThreadStateFilePath(projectId, threadId));
                project.Id = projectId;
                thread = project.Threads[0];
                thread.Id = threadId;
                Projects.Add(project);
                UpdateHasProjects();
                RefreshDisplayedProjects();
                AutomatonDebug.Log($"[ProjectsViewModel] CreateChatInFolderAsync: made project '{project.Name}' ({projectId})");
            }
            else
            {
                var threadId = Guid.NewGuid().ToString();
                thread = ChatThread.CreateNew(CreateThreadStateFilePath(project.Id, threadId));
                thread.Id = threadId;
                project.Threads.Add(thread);
                AutomatonDebug.Log($"[ProjectsViewModel] CreateChatInFolderAsync: project '{project.Name}' ({project.Id}) already here");
            }

            thread.Name = threadName;
            project.LastModifiedAt = DateTime.UtcNow;
            return (project, thread);
        });

        await SaveProjectsAsync();
        AutomatonDebug.Log($"[ProjectsViewModel] CreateChatInFolderAsync: Exit - '{result.thread.Name}' ({result.thread.Id}) in '{result.project.Name}'");
        return (result.project, result.thread);
    }

    /// <summary>
    /// Select a thread and notify listeners
    /// </summary>
    [RelayCommand]
    private void SelectThread(ChatThread? thread)
    {
        if (thread == null) return;

        var project = Projects.FirstOrDefault(candidate => candidate.Threads.Contains(thread));
        if (project == null) return;

        SelectedProject = project;
        SelectedThread = thread;
        project.ActiveThread = thread;
        project.LastModifiedAt = DateTime.UtcNow;

        ThreadSelected?.Invoke(this, new ProjectThreadSelectionEventArgs(project, thread));
    }

    /// <summary>
    /// Toggle project expansion
    /// </summary>
    [RelayCommand]
    private void ToggleProjectExpansion(Project? project)
    {
        if (project == null) return;
        project.IsExpanded = !project.IsExpanded;
    }

    /// <summary>
    /// Add a new thread to a specific project (used from UI)
    /// </summary>
    [RelayCommand]
    private async Task SelectProjectAndAddThreadAsync(Project? project)
    {
        if (project == null) return;

        SelectedProject = project;
        await AddThreadAsync();

        if (SelectedThread != null)
        {
            ThreadSelected?.Invoke(this, new ProjectThreadSelectionEventArgs(project, SelectedThread));
        }
    }

    /// <summary>
    /// Add a thread whose turns run in a separate headless host process. Identical to a
    /// normal thread apart from the flag; the host itself is spawned when the thread is
    /// opened, not here, so a thread that is never opened never costs a process.
    /// </summary>
    [RelayCommand]
    private async Task SelectProjectAndAddHeadlessThreadAsync(Project? project)
    {
        AutomatonDebug.Log("[ProjectsViewModel] SelectProjectAndAddHeadlessThreadAsync: Entry");

        if (project == null)
        {
            AutomatonDebug.LogWarning("[ProjectsViewModel] SelectProjectAndAddHeadlessThreadAsync: Exit - project is null");
            return;
        }

        SelectedProject = project;
        await AddThreadAsync();

        if (SelectedThread == null)
        {
            AutomatonDebug.LogWarning("[ProjectsViewModel] SelectProjectAndAddHeadlessThreadAsync: Exit - thread was not created");
            return;
        }

        SelectedThread.IsHeadless = true;
        SelectedThread.Name = $"Headless {DateTime.Now:MMM dd, HH:mm}";
        await SaveProjectsAsync();

        AutomatonDebug.Log($"[ProjectsViewModel] SelectProjectAndAddHeadlessThreadAsync: Exit - created {SelectedThread.Name}");
        ThreadSelected?.Invoke(this, new ProjectThreadSelectionEventArgs(project, SelectedThread));
    }

    /// <summary>
    /// Remove a project
    /// </summary>
    [RelayCommand]
    private async Task RemoveProjectAsync(Project? project)
    {
        if (project == null) return;

        DeleteProjectStateFiles(project);
        Projects.Remove(project);

        if (SelectedProject == project)
        {
            SelectedProject = null;
            SelectedThread = null;
        }

        await SaveProjectsAsync();

        AutomatonDebug.Log($"[ProjectsViewModel] Removed project: {project.Name}");
    }

    /// <summary>
    /// Remove a thread from a project
    /// </summary>
    [RelayCommand]
    private async Task RemoveThreadAsync(ChatThread? thread)
    {
        if (thread == null) return;

        var project = Projects.FirstOrDefault(candidate => candidate.Threads.Contains(thread));
        if (project == null) return;

        await DeleteThreadStateFileAsync(thread);
        project.RemoveThread(thread);
        project.LastModifiedAt = DateTime.UtcNow;

        if (SelectedThread == thread)
        {
            SelectedThread = project.ActiveThread;
        }

        await SaveProjectsAsync();

        AutomatonDebug.Log($"[ProjectsViewModel] Removed thread: {thread.Name}");
    }

    private void NormalizeProject(Project project)
    {
        project.Threads ??= [];

        if (string.IsNullOrWhiteSpace(project.Id))
        {
            project.Id = Guid.NewGuid().ToString();
        }

        if (project.Threads.Count == 0)
        {
            AutomatonDebug.Log($"[NormalizeProject] Creating new thread for project {project.Id} because Threads.Count == 0");
            var threadId = Guid.NewGuid().ToString();
            var thread = ChatThread.CreateNew(CreateThreadStateFilePath(project.Id, threadId));
            thread.Id = threadId;
            project.Threads.Add(thread);
        }

        foreach (var thread in project.Threads)
        {
            if (string.IsNullOrWhiteSpace(thread.Id))
            {
                thread.Id = Guid.NewGuid().ToString();
            }

            if (string.IsNullOrWhiteSpace(thread.StateFilePath))
            {
                thread.StateFilePath = CreateThreadStateFilePath(project.Id, thread.Id);
            }
        }

        if (project.ActiveThread == null || !project.Threads.Contains(project.ActiveThread))
        {
            project.ActiveThread = project.Threads[0];
        }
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

    private List<ProjectPersistenceSnapshot> CaptureProjectsForPersistence()
    {
        var snapshots = new List<ProjectPersistenceSnapshot>();
        var seenProjectPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var project in Projects)
        {
            if (string.IsNullOrWhiteSpace(project.FolderPath))
            {
                continue;
            }

            // Do NOT call NormalizeProject here - we want to capture the actual state for persistence,
            // not create new threads. NormalizeProject is for loading/display purposes only.
            var projectPathKey = NormalizePathKey(project.FolderPath);
            if (!seenProjectPaths.Add(projectPathKey))
            {
                AutomatonDebug.Log($"[ProjectsViewModel] Skipping duplicate in-memory project during save: {project.FolderPath}");
                continue;
            }

            var threads = new List<ThreadPersistenceSnapshot>();
            var seenThreadIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var thread in project.Threads)
            {
                if (string.IsNullOrWhiteSpace(thread.Id))
                {
                    thread.Id = Guid.NewGuid().ToString();
                }

                if (!seenThreadIds.Add(thread.Id))
                {
                    AutomatonDebug.Log($"[ProjectsViewModel] Skipping duplicate in-memory thread during save: {thread.Id}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(thread.StateFilePath))
                {
                    thread.StateFilePath = CreateThreadStateFilePath(project.Id, thread.Id);
                }

                threads.Add(new ThreadPersistenceSnapshot(
                    thread.Id,
                    thread.Name,
                    thread.StateFilePath,
                    thread.IsAutomationEnabled,
                    thread.CreatedAt,
                    thread.LastModifiedAt,
                    thread.IsDreamEnabled));
            }

            snapshots.Add(new ProjectPersistenceSnapshot(
                project.Id,
                string.IsNullOrWhiteSpace(project.Name) ? Path.GetFileName(project.FolderPath) ?? "Unknown" : project.Name,
                project.FolderPath,
                threads));
        }

        return snapshots;
    }

    private static string NormalizePathKey(string path)
    {
        var normalizedPath = path.Trim();

        try
        {
            normalizedPath = Path.GetFullPath(normalizedPath);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError("Exception in Dispose(): " + ex.Message + ex.InnerException + ex.StackTrace);
        }

        return normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string CreateThreadStateFilePath(string projectId, string threadId)
    {
        return Path.Combine("projects", projectId, $"{threadId}.json");
    }

    private void DeleteProjectStateFiles(Project project)
    {
        // Project-related data (Goals, Files, Tools) is now stored in the centralized SQLite database
        // and is automatically cascade-deleted when the project is deleted via ConfigDatabase.DeleteProject().
        // Thread state files in project folders are handled separately by ConversationPersistenceService.
    }

    private Task DeleteThreadStateFileAsync(ChatThread thread)
    {
        // Thread state files are still stored in project folders for backwards compatibility
        if (!string.IsNullOrWhiteSpace(thread.StateFilePath))
        {
            var baseDir = Path.GetDirectoryName(thread.StateFilePath) ?? "";
            if (!string.IsNullOrEmpty(baseDir) && Directory.Exists(baseDir))
            {
                var fullPath = Path.Combine(_workingDirectory, ".automaton", thread.StateFilePath);
                if (File.Exists(fullPath))
                {
                    return Task.Run(() =>
                    {
                        try
                        {
                            File.Delete(fullPath);
                        }
                        catch (Exception ex)
                        {
                            AutomatonDebug.LogError($"[ProjectsViewModel] Error deleting thread state file: {ex.Message}");
                        }
                    });
                }
            }
        }

        return Task.CompletedTask;
    }

    private void OnProjectsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshDisplayedProjects();
        UpdateHasProjects();
    }

    private void UpdateHasProjects()
    {
        HasProjects = Projects.Count > 0;
    }

    private sealed record ThreadPersistenceSnapshot(
        string Id,
        string Name,
        string StateFilePath,
        bool IsAutomationEnabled,
        DateTime CreatedAt,
        DateTime LastModifiedAt,
        bool IsDreamEnabled);

    private sealed record ProjectPersistenceSnapshot(
        string Id,
        string Name,
        string FolderPath,
        List<ThreadPersistenceSnapshot> Threads);
}
