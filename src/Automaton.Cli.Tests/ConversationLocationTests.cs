using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class ConversationLocationTests
{
    private readonly string _root = Path.Combine(CliTestEnvironment.HomeDirectory, "locations", Guid.NewGuid().ToString("N"));

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private string Project(string path)
    {
        var id = Guid.NewGuid().ToString();
        ConfigDatabase.Instance.SaveProject(id, "Project " + id, path);
        return id;
    }

    [Fact]
    public void Workspace_restore_uses_saved_directory_and_worktree_instead_of_launch_folder()
    {
        var saved = Folder("saved");
        var worktree = Folder("worktree");
        var launch = Folder("launch");
        var state = new ConversationState { Directory = saved, Worktree = worktree };

        var location = CliConversationLocation.Resolve(ConfigDatabase.Instance, state, launch);
        var context = new ToolContext { ProjectId = "previous", ProjectName = "old", ProjectPath = launch };
        location.Apply(context);

        Assert.Equal(saved, context.Directory);
        Assert.Equal(worktree, context.Worktree);
        Assert.Null(context.ProjectId);
        Assert.Null(context.ProjectName);
        Assert.Null(context.ProjectPath);
    }

    [Fact]
    public void New_project_chat_gets_registered_folder_and_complete_project_identity()
    {
        var projectPath = Folder("project");
        var launch = Folder("launch");
        var projectId = Project(projectPath);

        var location = CliConversationLocation.Resolve(ConfigDatabase.Instance, null, launch, projectId);
        var context = new ToolContext();
        location.Apply(context);

        Assert.Equal(projectId, context.ProjectId);
        Assert.Equal("Project " + projectId, context.ProjectName);
        Assert.Equal(projectPath, context.ProjectPath);
        Assert.Equal(projectPath, context.Directory);
        Assert.Equal(projectPath, context.Worktree);
    }

    [Fact]
    public void Existing_project_chat_restores_subdirectory_and_worktree_inside_its_project()
    {
        var projectPath = Folder("project");
        var directory = Folder("project/src");
        var worktree = Folder("project/worktree");
        var id = Project(projectPath);
        var state = new ConversationState { ProjectId = id, Directory = directory, Worktree = worktree };

        var location = CliConversationLocation.Resolve(ConfigDatabase.Instance, state, Folder("launch"), id);

        Assert.Equal(directory, location.Directory);
        Assert.Equal(worktree, location.Worktree);
    }

    [Fact]
    public void Legacy_save_with_another_projects_launch_folder_uses_the_selected_project()
    {
        var selected = Folder("project");
        // A shared prefix is not enough: project-other is outside project.
        var wrong = Folder("project-other");
        var id = Project(selected);
        var state = new ConversationState { Directory = wrong, Worktree = wrong };

        var location = CliConversationLocation.Resolve(ConfigDatabase.Instance, state, wrong, id);

        Assert.Equal(selected, location.Directory);
        Assert.Equal(selected, location.Worktree);
    }

    [Fact]
    public void Mismatched_saved_project_is_rejected()
    {
        var id = Project(Folder("project"));
        var state = new ConversationState { ProjectId = "different", Directory = Folder("other") };

        Assert.Throws<InvalidOperationException>(() => CliConversationLocation.Resolve(ConfigDatabase.Instance, state, _root, id));
    }

    [Fact]
    public void Missing_registered_folder_is_rejected_instead_of_falling_back_to_launch()
    {
        var launch = Folder("launch");
        var id = Project(Path.Combine(_root, "missing"));

        Assert.Throws<DirectoryNotFoundException>(() => CliConversationLocation.Resolve(ConfigDatabase.Instance, null, launch, id));
    }

    [Fact]
    public void Missing_saved_subdirectory_is_rejected_instead_of_changing_execution_location()
    {
        var path = Folder("project");
        var id = Project(path);
        var state = new ConversationState { ProjectId = id, Directory = Path.Combine(path, "missing") };

        Assert.Throws<DirectoryNotFoundException>(() => CliConversationLocation.Resolve(ConfigDatabase.Instance, state, path, id));
    }

    [Fact]
    public void Missing_project_on_startup_is_rejected()
    {
        var state = new ConversationState { ProjectId = Guid.NewGuid().ToString(), Directory = Folder("saved") };

        Assert.Throws<InvalidOperationException>(() => CliConversationLocation.Resolve(ConfigDatabase.Instance, state, _root));
    }

    [Fact]
    public async Task Prepared_chats_read_identically_named_files_from_their_own_projects()
    {
        var launchDirectory = Environment.CurrentDirectory;
        var first = await Chat("first");
        var second = await Chat("second");
        var context = new ToolContext { AskPermissionCallback = _ => Task.CompletedTask };
        var read = new ReadTool();

        first.Location.Apply(context);
        var firstRead = await read.ExecuteAsync(JsonSerializer.Serialize(new { filePath = "marker.txt" }), context);
        Assert.Contains("first project marker", firstRead.Output);

        second.Location.Apply(context);
        var secondRead = await read.ExecuteAsync(JsonSerializer.Serialize(new { filePath = "marker.txt" }), context);
        Assert.Contains("second project marker", secondRead.Output);
        Assert.Equal(second.Location.ProjectId, context.ProjectId);
        Assert.NotEqual(first.Location.ProjectId, context.ProjectId);
        Assert.Equal(launchDirectory, Environment.CurrentDirectory);
    }

    [Fact]
    public async Task Stale_or_cross_project_thread_selection_is_rejected_before_activation()
    {
        var activation = await Chat("first");
        var otherProject = Project(Folder("other"));
        var thread = ConfigDatabase.Instance.GetAllThreads(includeArchived: false).Single(row => row["ProjectId"] as string == activation.Location.ProjectId);

        await Assert.ThrowsAsync<InvalidOperationException>(() => CliLocalConversationActivation.PrepareAsync(
            ConfigDatabase.Instance, otherProject, (string)thread["Id"]!, (string)thread["StateFilePath"]!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CliLocalConversationActivation.PrepareAsync(
            ConfigDatabase.Instance, activation.Location.ProjectId!, (string)thread["Id"]!, "stale-state-id"));
    }

    private async Task<CliLocalConversationActivation> Chat(string name)
    {
        var path = Folder(name);
        await File.WriteAllTextAsync(Path.Combine(path, "marker.txt"), name + " project marker");
        var projectId = Project(path);
        var threadId = Guid.NewGuid().ToString();
        var stateId = Guid.NewGuid().ToString();
        ConfigDatabase.Instance.SaveThread(threadId, projectId, name, stateId, false, DateTime.UtcNow, DateTime.UtcNow);
        var persistence = new ConversationPersistenceService(stateId, projectId);
        Assert.True(await persistence.SaveStateAsync(new ConversationState
        {
            SessionId = threadId,
            Directory = path,
            Worktree = path,
            Messages = [new Message { Role = "user", Content = "Saved chat" }]
        }));

        return await CliLocalConversationActivation.PrepareAsync(ConfigDatabase.Instance, projectId, threadId, stateId);
    }
}
