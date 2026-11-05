using System.Collections;
using System.Reflection;
using Automaton.AI.Interfaces;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;
using CliApplication = Automaton.Cli.Services.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class WorkspacePageTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private readonly CliWorkspaceService _workspace = new();
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "workspace-page", Guid.NewGuid().ToString("N"))).FullName;
    public WorkspacePageTests()
    {
        Tui.Init(new FakeDriver());
        _shell = new AppShell();
        _shell.InitializeUi();
        Pump();
        SynchronizationContext.SetSynchronizationContext(_previous);
        _shell.Projects.MutationHandler = _shell.Chats.MutationHandler = (_, action) => action();
    }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }

    [Fact]
    public async Task Project_page_registers_a_folder_and_creates_a_named_chat_through_keyboard_prompts()
    {
        _shell.Navigate("projects"); Pump();
        Key((Key)'f');
        await Answer(_folder);
        await Until(() => _workspace.Projects().Any(project => project.Path == _folder));
        var project = _workspace.Projects().Single(project => project.Path == _folder);
        await Select(_shell.Projects, item => item.Tag is CliProject value && value.Id == project.Id);
        Key((Key)'n');
        await Answer("New from terminal");
        await Until(() => _workspace.Chats(project: project.Id).Count == 1);
        var created = Assert.Single(_workspace.Chats(project: project.Id));
        Assert.Equal("New from terminal", created.Name);
        await Until(() => Current == _shell.Chats);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
    }

    [Fact]
    public async Task Chat_page_renames_archives_restores_and_opens_the_selected_record()
    {
        var project = _workspace.AddProject(_folder);
        var chat = await _workspace.CreateChatAsync(project.Id, "Initial");
        CliChat? opened = null;
        _shell.Chats.OpenRequested = selected => { opened = selected; return Task.CompletedTask; };
        _shell.Chats.SetProject(project.Id);
        _shell.Navigate("chats"); Pump();
        await Select(_shell.Chats, item => item.Tag is CliChat value && value.StateId == chat.StateId);
        Key((Key)'s'); await Answer("Renamed in terminal");
        await Until(() => _workspace.ResolveChat(chat.StateId).Name == "Renamed in terminal");
        await Select(_shell.Chats, item => item.Tag is CliChat value && value.Name == "Renamed in terminal");
        Key((Key)'x');
        await Until(() => _workspace.ResolveChat(chat.StateId).Archived);
        Key((Key)'u');
        await Select(_shell.Chats, item => item.Tag is CliChat value && value.StateId == chat.StateId && value.Archived);
        Key((Key)'x');
        await Until(() => !_workspace.ResolveChat(chat.StateId).Archived);
        await Select(_shell.Chats, item => item.Tag is CliChat value && value.StateId == chat.StateId && !value.Archived);
        Key(Terminal.Gui.Key.Enter);
        await Until(() => opened != null);
        Assert.Equal(chat.StateId, opened!.StateId);
    }

    [Fact]
    public async Task Navigating_away_cancels_registration_without_a_late_write_or_prompt()
    {
        _shell.Navigate("projects"); Pump();
        Key((Key)'f');
        await Until(() => _shell.Projects.Root.Subviews.OfType<TextField>().Any());
        _shell.Navigate("chat"); Pump();
        await Task.Delay(30); Pump();
        Assert.DoesNotContain(_workspace.Projects(), project => project.Path == _folder);
        Assert.Empty(_shell.Projects.Root.Subviews.OfType<TextField>());
    }

    [Fact]
    public async Task JSON_export_is_complete_and_never_overwrites_an_existing_file()
    {
        var project = _workspace.AddProject(_folder);
        var chat = await _workspace.CreateChatAsync(project.Id, "Export");
        var file = Path.Combine(_folder, "chat.json");
        _shell.Chats.SetProject(project.Id); _shell.Navigate("chats"); Pump();
        await Select(_shell.Chats, item => item.Tag is CliChat value && value.StateId == chat.StateId);
        Key((Key)'w'); await Answer(file);
        await Until(() => File.Exists(file));
        var original = await File.ReadAllTextAsync(file);
        Assert.Contains(chat.StateId, original);
        Key((Key)'w'); await Answer(file);
        await Until(() => Footer(_shell.Chats).Contains("already exists"));
        Assert.Equal(original, await File.ReadAllTextAsync(file));
        Assert.Empty(Directory.EnumerateFiles(_folder, "*.tmp"));
    }

    [Fact]
    public async Task Application_workspace_guard_rejects_changes_during_a_turn_and_opens_standalone_saved_runs()
    {
        await using var app = new CliApplication(new AppConfig { DefaultProvider = "mock", Providers = new()
        { ["mock"] = new ProviderConfig { Type = "mock", DefaultModel = "model" } } });
        var stateId = "page-run-" + Guid.NewGuid().ToString("N");
        var persistence = new CliConversationPersistence(stateId);
        await persistence.LoadStateAsync();
        Assert.True(await persistence.SaveStateAsync(new ConversationState { Directory = _folder, Worktree = _folder,
            Messages = [new Message { Id = Guid.NewGuid().ToString(), Role = "user", Content = "Stored run" }] }));
        var context = new ToolContext();
        IAIProvider provider = await app.SwitchToSavedChatAsync(_shell.Chat, context, stateId);
        app.ConfigureWorkspacePages(_shell, context, () => provider, next => provider = next);
        Assert.Equal(_folder, context.Directory);
        Assert.Equal("Stored run", context.Messages.Single().Content);
        var turns = (CliTurnCoordinator)typeof(CliApplication).GetField("_turns", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = turns.RunAsync(_shell.Chat, context, default, async _ => { entered.TrySetResult(); await finish.Task; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var changed = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _shell.Chats.MutationHandler!(stateId, () => { changed = true; return Task.CompletedTask; }));
        Assert.False(changed);
        finish.TrySetResult(); await run.WaitAsync(TimeSpan.FromSeconds(3));
        await _shell.Chats.MutationHandler!(stateId, async () => { await _workspace.RenameChatAsync(stateId, "Live renamed run"); });
        Assert.Equal("Live renamed run", _workspace.ResolveChat(stateId).Name);
        Assert.Equal(_folder, context.Worktree);
        Assert.Single(context.Messages);
    }

    [Fact]
    public async Task Delete_requires_explicit_confirmation_and_rejects_the_active_chat()
    {
        var project = _workspace.AddProject(_folder);
        var chat = await _workspace.CreateChatAsync(project.Id, "Protected chat");
        _shell.Chats.IsActiveChat = state => state == chat.StateId;
        _shell.Chats.SetProject(project.Id); _shell.Navigate("chats"); Pump();
        await Select(_shell.Chats, item => item.Tag is CliChat value && value.StateId == chat.StateId);
        Key((Key)'d'); await UiActionTestDriver.ConfirmAsync(_shell.Chats, "Delete");
        await Until(() => Footer(_shell.Chats).Contains("Open another chat"));
        Assert.Equal(chat.StateId, _workspace.ResolveChat(chat.StateId).StateId);
        _shell.Chats.IsActiveChat = _ => false;
        Key((Key)'d'); await UiActionTestDriver.ConfirmAsync(_shell.Chats, "Cancel");
        await Task.Delay(20); Pump();
        Assert.Equal(chat.StateId, _workspace.ResolveChat(chat.StateId).StateId);
        Key((Key)'d'); await UiActionTestDriver.ConfirmAsync(_shell.Chats, "Delete");
        await Until(() => _workspace.Chats(true, project.Id).Count == 0);
        Assert.True(Directory.Exists(_folder));
    }

    private IShellPage? Current => Tui.Top.Subviews.OfType<ContentHost>().Single().Current;
    private static string Footer(ListPageBase page) => page.Root.Subviews.OfType<Label>().First().Text.ToString() ?? string.Empty;
    private async Task Select(ListPageBase page, Func<PageListItem, bool> predicate)
    {
        var list = page.Root.Subviews.OfType<ListView>().Single();
        await Until(() => list.Source != null && ((IList)list.Source.ToList()).Cast<PageListItem>().Any(predicate));
        var items = ((IList)list.Source!.ToList()).Cast<PageListItem>().ToList();
        list.SelectedItem = items.FindIndex(item => predicate(item)); list.SetFocus();
    }
    private async Task Answer(string text)
    {
        await Until(() => Current?.Root.Subviews.OfType<TextField>().Any() == true);
        Current!.Root.Subviews.OfType<TextField>().Single().Text = text;
        Key(Terminal.Gui.Key.Enter); Pump();
    }
    private static void Key(Key key) => UiActionTestDriver.ActionOrKey(key);
    private static void Pump() { for (var i = 0; i < 8; i++) Tui.MainLoop?.MainIteration(); }
    private static async Task Until(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(4);
        while (!condition() && DateTime.UtcNow < until) { Pump(); await Task.Delay(10); }
        Pump(); Assert.True(condition(), "The UI operation did not complete.");
    }
}
