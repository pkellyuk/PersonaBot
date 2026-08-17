using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Automaton.UI.Models;

/// <summary>
/// Represents a single chat thread within a project
/// </summary>
public partial class ChatThread : ObservableObject
{
    [ObservableProperty]
    private string _id = Guid.NewGuid().ToString();

    [ObservableProperty]
    private string _name = "New Chat";

    [ObservableProperty]
    private DateTime _createdAt = DateTime.UtcNow;

    [ObservableProperty]
    private DateTime _lastModifiedAt = DateTime.UtcNow;

    [ObservableProperty]
    private string _stateFilePath = string.Empty;

    [ObservableProperty]
    private bool _isAutomationEnabled;

    [ObservableProperty]
    private bool _isDreamEnabled;

    /// <summary>
    /// Runs this thread's turns in a separate headless host process rather than in this
    /// app. Deliberately a flag and not a device id: the host is disposable and its id
    /// changes every time one is spawned, so the durable fact is "this thread wants a
    /// host", and which host it currently has is runtime state. See XPSEP.md.
    /// </summary>
    [ObservableProperty]
    private bool _isHeadless;

    /// <summary>
    /// Creates a new chat thread with a default name based on timestamp
    /// </summary>
    public static ChatThread CreateNew(string stateFilePath)
    {
        return new ChatThread
        {
            Id = Guid.NewGuid().ToString(),
            Name = $"Chat {DateTime.Now:MMM dd, HH:mm}",
            CreatedAt = DateTime.UtcNow,
            LastModifiedAt = DateTime.UtcNow,
            StateFilePath = stateFilePath
        };
    }
}
