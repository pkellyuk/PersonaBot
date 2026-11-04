using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>Resolves a local chat's execution location before activation mutates live state.</summary>
internal sealed record CliConversationLocation(
    string Directory,
    string Worktree,
    string? ProjectId,
    string? ProjectName,
    string? ProjectPath)
{
    internal static CliConversationLocation Resolve(
        ConfigDatabase database,
        ConversationState? state,
        string fallbackDirectory,
        string? selectedProjectId = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        var projectId = selectedProjectId ?? state?.ProjectId;
        if (string.IsNullOrWhiteSpace(projectId))
        {
            var directory = ExistingDirectory(string.IsNullOrWhiteSpace(state?.Directory) ? fallbackDirectory : state.Directory);
            var worktree = ExistingDirectory(string.IsNullOrWhiteSpace(state?.Worktree) ? directory : state.Worktree);
            return new(directory, worktree, null, null, null);
        }

        if (!string.IsNullOrWhiteSpace(selectedProjectId) &&
            !string.IsNullOrWhiteSpace(state?.ProjectId) &&
            !string.Equals(selectedProjectId, state.ProjectId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The saved conversation belongs to a different project. The current chat was not changed.");
        }

        var project = database.GetProject(projectId)
            ?? throw new InvalidOperationException("The conversation's project no longer exists. The current chat was not changed.");
        var projectPath = ExistingDirectory(project["Path"] as string);
        // Old CLI saves could contain the launch folder of a different project.
        // The selected project's registered path is authoritative; restore saved
        // subdirectories/worktrees only when they remain within that project.
        var directoryPath = RestoreProjectDirectory(state?.Directory, projectPath);
        var worktreePath = RestoreProjectDirectory(state?.Worktree, projectPath);
        var projectName = project["Name"] as string;
        return new(directoryPath, worktreePath, projectId,
            string.IsNullOrWhiteSpace(projectName) ? projectId : projectName, projectPath);
    }

    internal void Apply(ToolContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Directory = Directory;
        context.Worktree = Worktree;
        context.ProjectId = ProjectId;
        context.ProjectName = ProjectName;
        context.ProjectPath = ProjectPath;
    }

    private static string RestoreProjectDirectory(string? saved, string projectPath)
    {
        if (string.IsNullOrWhiteSpace(saved) || !Path.IsPathFullyQualified(saved))
        {
            return projectPath;
        }

        var relative = Path.GetRelativePath(projectPath, saved);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return projectPath;
        }

        return ExistingDirectory(saved);
    }

    private static string ExistingDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            !System.IO.Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException("The conversation's working folder is missing or is not an absolute path. Choose an existing project folder before continuing.");
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    }
}

internal sealed record CliLocalConversationActivation(
    CliConversationPersistence Persistence,
    ConversationState? State,
    CliConversationLocation Location)
{
    internal static async Task<CliLocalConversationActivation> PrepareAsync(ConfigDatabase database, CliChat chat)
    {
        if (chat.ThreadId != null && chat.ProjectId != null)
            return await PrepareAsync(database, chat.ProjectId, chat.ThreadId, chat.StateId);
        var current = new CliWorkspaceService().ResolveChat(chat.StateId);
        if (current.ProjectId != chat.ProjectId || current.ThreadId != chat.ThreadId)
            throw new InvalidOperationException("The selected chat changed ownership. Refresh and select it again.");
        var persistence = new CliConversationPersistence(chat.StateId, chat.ProjectId);
        var state = await persistence.LoadStateAsync()
            ?? throw new InvalidOperationException("The selected conversation no longer exists.");
        if (state.ProjectId != chat.ProjectId) throw new InvalidOperationException("The saved conversation belongs to another project.");
        return new(persistence, state, CliConversationLocation.Resolve(database, state, Environment.CurrentDirectory, chat.ProjectId));
    }

    internal static async Task<CliLocalConversationActivation> PrepareAsync(
        ConfigDatabase database, string projectId, string threadId, string stateId)
    {
        ArgumentNullException.ThrowIfNull(database);
        var thread = database.GetThread(threadId);
        if (thread == null || !string.Equals(thread["ProjectId"] as string, projectId, StringComparison.Ordinal) ||
            !string.Equals(thread["StateFilePath"] as string, stateId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The selected chat has changed or belongs to a different project. Refresh the tree and try again.");
        }

        var persistence = new CliConversationPersistence(stateId, projectId);
        var state = await persistence.LoadStateAsync();
        var location = CliConversationLocation.Resolve(database, state, Environment.CurrentDirectory, projectId);
        return new(persistence, state, location);
    }
}
