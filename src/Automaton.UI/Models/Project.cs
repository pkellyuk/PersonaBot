using System;
using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.Models;

/// <summary>
/// Represents a project folder with multiple chat threads, goals, files, and tools
/// </summary>
public partial class Project : ObservableObject
{
    [ObservableProperty]
    private string _id = Guid.NewGuid().ToString();

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _folderPath = string.Empty;

    [ObservableProperty]
    private DateTime _createdAt = DateTime.UtcNow;

    [ObservableProperty]
    private DateTime _lastModifiedAt = DateTime.UtcNow;

    [ObservableProperty]
    private ObservableCollection<ChatThread> _threads = [];

    [ObservableProperty]
    private ChatThread? _activeThread;

    [ObservableProperty]
    private bool _isExpanded;

    /// <summary>
    /// Active view type for this project: "ChatThread", "Goals", "Files", or "Tools"
    /// </summary>
    [ObservableProperty]
    private string _activeViewType = "ChatThread";

    /// <summary>
    /// Creates a new project from a folder path
    /// </summary>
    public static Project FromFolder(string folderPath, string initialThreadStateFilePath)
    {
        var project = new Project
        {
            Id = Guid.NewGuid().ToString(),
            FolderPath = folderPath,
            Name = Path.GetFileName(folderPath) ?? folderPath,
            CreatedAt = DateTime.UtcNow,
            LastModifiedAt = DateTime.UtcNow,
            Threads = []
        };

        // Create an initial chat thread
        project.Threads.Add(ChatThread.CreateNew(initialThreadStateFilePath));
        project.ActiveThread = project.Threads[0];

        return project;
    }

    /// <summary>
    /// Adds a new thread to this project
    /// </summary>
    public ChatThread AddThread(string stateFilePath)
    {
        var thread = ChatThread.CreateNew(stateFilePath);
        Threads.Add(thread);
        ActiveThread = thread;
        LastModifiedAt = DateTime.UtcNow;
        return thread;
    }

    /// <summary>
    /// Removes a thread from this project
    /// </summary>
    public void RemoveThread(ChatThread thread)
    {
        Threads.Remove(thread);
        if (ActiveThread == thread)
        {
            ActiveThread = Threads.Count > 0 ? Threads[0] : null;
        }
        LastModifiedAt = DateTime.UtcNow;
    }
}
