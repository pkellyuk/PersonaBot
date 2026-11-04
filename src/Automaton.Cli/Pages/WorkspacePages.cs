using System.Text.Json;
using Automaton.Cli.Services;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

internal abstract class WorkspaceListPage(string id, string title) : ListPageBase(id, title)
{
    private int _busy;
    private readonly object _actionSync = new();
    private Task _actionCompletion = Task.CompletedTask;
    /// <summary>Completes after the current action and its cleanup, including the busy guard.</summary>
    internal Task ActionCompletion { get { lock (_actionSync) return _actionCompletion; } }
    internal Func<string?, Func<Task>, Task>? MutationHandler { get; set; }
    protected readonly CliWorkspaceService Workspace = new();

    protected void RunAction(Func<CancellationToken, Task> action)
    {
        var token = PageToken;
        TaskCompletionSource? completion = null;
        lock (_actionSync)
        {
            if (_busy == 0)
            {
                _busy = 1; completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _actionCompletion = completion.Task;
            }
        }
        if (completion == null) { SetFooter("An action is already pending."); return; }
        _ = RunAsync();
        async Task RunAsync()
        {
            try { token.ThrowIfCancellationRequested(); await action(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { SetFooter($"Action failed: {ex.Message}"); }
            finally { lock (_actionSync) { _busy = 0; completion.TrySetResult(); } }
        }
    }

    protected Task MutateAsync(string? stateId, Func<Task> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (MutationHandler == null) throw new InvalidOperationException("Workspace actions are still initializing. Try again shortly.");
        return MutationHandler(stateId, async () => { token.ThrowIfCancellationRequested(); await action(); });
    }
}

internal sealed class ProjectsPage() : WorkspaceListPage("projects", "Projects")
{
    internal Action<string?>? ShowChatsRequested { get; set; }
    protected override Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
        => Task.FromResult(Workspace.Projects().Select(project => new PageListItem($"{project.Name} — {project.Path}", project, project.Id)).ToList());
    protected override string BuildFooter() => "Actions manages projects. Enter opens the selected project's chats.";
    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        var project = SelectedItem?.Tag as CliProject;
        var key = args.KeyEvent.Key;
        if (key is not ((Key)'f' or Key.F or (Key)'n' or Key.N or Key.Enter or (Key)'o' or Key.O or (Key)'s' or Key.S or (Key)'d' or Key.D or (Key)'v' or Key.V)) return;
        args.Handled = true;
        RunAction(token => ExecuteProjectActionAsync(key, project, token));
    }

    internal void InvokeTreeAction(string projectId, Key key)
    {
        RequestSelection(projectId);
        RunAction(token => ExecuteProjectActionAsync(key, Workspace.Projects().SingleOrDefault(project => project.Id == projectId), token));
    }

    private async Task ExecuteProjectActionAsync(Key key, CliProject? project, CancellationToken token)
    {
        if (key is (Key)'f' or Key.F)
        {
            var folder = await PromptOnUiAsync("Existing project folder:", token);
            if (string.IsNullOrWhiteSpace(folder)) return;
            await MutateAsync(null, () => { Workspace.AddProject(folder); return Task.CompletedTask; }, token);
            Refresh(); return;
        }
        if (project == null) throw new InvalidOperationException("Select a project, or choose Actions > Register folder.");
        if (key is Key.Enter or (Key)'o' or Key.O) { ShowChatsRequested?.Invoke(project.Id); return; }
        if (key is (Key)'v' or Key.V) { ShowDetailsOnUi("Project", $"{project.Name}\n{project.Path}\nId: {project.Id}", token); return; }
        if (key is (Key)'n' or Key.N)
        {
            var name = await PromptOnUiAsync("New chat name:", token);
            if (string.IsNullOrWhiteSpace(name)) return;
            await MutateAsync(null, async () => { await Workspace.CreateChatAsync(project, name, token); }, token);
            ShowChatsRequested?.Invoke(project.Id); return;
        }
        if (key is (Key)'s' or Key.S)
        {
            var name = await PromptOnUiAsync("New project name:", token);
            if (string.IsNullOrWhiteSpace(name)) return;
            await MutateAsync(null, () => { Workspace.RenameProject(project, name); return Task.CompletedTask; }, token);
        }
        else
        {
            if (!await ConfirmDetailsAndWaitAsync("Unregister project", $"{project.Name}\n{project.Path}\n\nUnregister this empty project? Its folder is preserved.", "Unregister", token)) return;
            await MutateAsync(null, () => { Workspace.RemoveEmptyProject(project); return Task.CompletedTask; }, token);
        }
        Refresh();
    }
}

internal sealed class ChatsPage() : WorkspaceListPage("chats", "Chats")
{
    internal Action<string>? HistoryRequested { get; set; }
    private string? _project;
    private bool _all;
    internal Func<CliChat, Task>? OpenRequested { get; set; }
    internal Func<string, bool>? IsActiveChat { get; set; }
    internal void SetProject(string? project) { _project = project; Refresh(); }
    protected override Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
        => Task.FromResult(Workspace.Chats(_all, _project).Select(chat => new PageListItem(
            $"{(chat.Archived ? "[archived] " : string.Empty)}{chat.Name} — {chat.ProjectName ?? "workspace"}", chat, chat.StateId)).ToList());
    protected override string BuildFooter() => $"{(_project == null ? "All local projects" : "Selected local project")} · {(_all ? "Including archived" : "Active chats")} · Actions manages chats.";
    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        var chat = SelectedItem?.Tag as CliChat;
        var project = _project ?? chat?.ProjectId;
        var key = args.KeyEvent.Key;
        if (key is not (Key.Enter or (Key)'o' or Key.O or (Key)'b' or Key.B or (Key)'j' or Key.J or (Key)'n' or Key.N or (Key)'s' or Key.S or (Key)'x' or Key.X or (Key)'u' or Key.U or (Key)'f' or Key.F or (Key)'w' or Key.W or (Key)'h' or Key.H or (Key)'d' or Key.D or (Key)'v' or Key.V or (Key)'p' or Key.P or (Key)'k' or Key.K or (Key)'r' or Key.R or (Key)'q' or Key.Q or (Key)'i' or Key.I)) return;
        args.Handled = true;
        RunAction(token => ExecuteChatActionAsync(key, chat, project, token));
    }

    internal void InvokeTreeAction(string threadId, string projectId, Key key)
    {
        RunAction(token =>
        {
            var chat = Workspace.Chats(true, projectId).SingleOrDefault(chat => chat.ThreadId == threadId)
                ?? throw new InvalidOperationException("This chat is no longer in the selected project. Refresh the tree.");
            RequestSelection(chat.StateId);
            return ExecuteChatActionAsync(key, chat, projectId, token);
        });
    }

    private async Task ExecuteChatActionAsync(Key key, CliChat? chat, string? project, CancellationToken token)
    {
        if (key is (Key)'u' or Key.U) { _all = !_all; Refresh(); return; }
        if (key is (Key)'f' or Key.F) { SetProject(null); return; }
        if (key is (Key)'n' or Key.N)
        {
            if (project == null) throw new InvalidOperationException("Select a project on Projects before creating its chat.");
            var owner = Workspace.Projects().SingleOrDefault(item => item.Id == project)
                ?? throw new InvalidOperationException("The selected project no longer exists. Refresh the project list.");
            var name = await PromptOnUiAsync("New chat name:", token);
            if (string.IsNullOrWhiteSpace(name)) return;
            await MutateAsync(null, async () => { await Workspace.CreateChatAsync(owner, name, token); }, token);
            Refresh(); return;
        }
        if (key is (Key)'i' or Key.I)
        {
            var file = await PromptOnUiAsync("Chat JSON export file:", token);
            if (string.IsNullOrWhiteSpace(file)) return;
            CliProject? owner;
            if (_project != null) owner = Workspace.ResolveProject(_project);
            else
            {
                var destinations = Workspace.Projects();
                var labels = new[] { "Standalone workspace" }.Concat(destinations.Select(item => $"{item.Name} — {item.Id}")).ToList();
                var destination = await ChooseOnUiAsync("Import destination", labels, token);
                if (destination == null) return;
                owner = destination == labels[0] ? null : destinations[labels.IndexOf(destination) - 1];
            }
            var review = await Workspace.ReviewChatImportAsync(file, owner, token: token);
            var confirmation = $"Import {review.Name} into {owner?.Name ?? "standalone workspace"}?\n{review.Export.FullTranscript.Count} history rows, {review.Export.Summaries.Count} chapters.\nNew ASK chat; no tools replayed. Source attachment files are not included.\nSHA-256: {review.Sha256}";
            if (!await ConfirmDetailsAndWaitAsync("Review chat import", confirmation, "Import", token)) return;
            CliChat? imported = null;
            await MutateAsync(null, async () => { imported = await Workspace.ImportChatAsync(review, token); }, token);
            RequestSelection(imported!.StateId); Refresh(); return;
        }
        if (chat == null) throw new InvalidOperationException("Select a chat first.");
        if (key is (Key)'p' or Key.P or (Key)'k' or Key.K or (Key)'r' or Key.R or (Key)'q' or Key.Q)
        {
            if (key is (Key)'q' or Key.Q) { ShowRecoveryHistory(chat, 0, token); return; }
            var review = Workspace.ReviewRecovery(chat);
            if (key is (Key)'p' or Key.P)
            {
                static string Excerpt(string? text) => text == null ? "No saved version" : text.Length <= 20000 ? text : text[..20000] + "\n… preview truncated; JSON export retains the full payload.";
                ShowDetailsOnUi("Interrupted checkpoint", $"Saved revision: {review.CanonicalRevision}; checkpoint base: {review.BaseRevision}\nReview: {review.Token}\n\nSaved version:\n{Excerpt(review.Canonical)}\n\nInterrupted version:\n{Excerpt(review.Snapshot)}", token); return;
            }
            if (IsActiveChat?.Invoke(chat.StateId) == true) throw new InvalidOperationException("Open another chat before resolving this conversation's checkpoint.");
            var fork = key is (Key)'r' or Key.R;
            var confirmation = fork ? "Keep both" : "Keep saved";
            var explanation = fork ? "Keep saved chat and make an ASK-mode recovered copy; archive both original payloads." : "Keep saved chat; archive both original payloads and unblock it.";
            if (!await ConfirmDetailsAndWaitAsync("Resolve interrupted checkpoint", $"{chat.Name}\n{chat.StateId}\nSaved revision {review.CanonicalRevision}; checkpoint base {review.BaseRevision}.\n\n{explanation}\nNo work will be replayed.", confirmation, token)) return;
            CliRecoveryResolution? resolution = null;
            await MutateAsync(chat.StateId, async () =>
            {
                if (IsActiveChat?.Invoke(chat.StateId) == true) throw new InvalidOperationException("Open another chat before resolving this conversation's checkpoint.");
                resolution = await Workspace.ResolveRecoveryAsync(chat, review.Token, fork, token: token);
            }, token);
            Refresh(); if (resolution!.RecoveredChat is { } copy) RequestSelection(copy.StateId);
            SetFooter("Recovery evidence archived: " + resolution.ArchiveId + ". No work was replayed."); return;
        }
        if (key is (Key)'b' or Key.B)
        {
            CliChat? cloned = null;
            await MutateAsync(null, async () => { cloned = await Workspace.CloneChatAsync(chat, token: token); }, token);
            SetProject(cloned!.ProjectId); RequestSelection(cloned.StateId);
            if (OpenRequested != null) await OpenRequested(cloned);
            else SetFooter($"Cloned as {cloned.Name}.");
            return;
        }
        if (key is (Key)'j' or Key.J) { HistoryRequested?.Invoke(chat.StateId); return; }
        if (key is Key.Enter or (Key)'o' or Key.O)
        {
            if (OpenRequested == null) throw new InvalidOperationException("Chat activation is still initializing.");
            await OpenRequested(chat); return;
        }
        if (key is (Key)'v' or Key.V)
        {
            await MutateAsync(null, () =>
            {
                ShowDetailsOnUi("Chat", JsonSerializer.Serialize(Workspace.Export(chat), new JsonSerializerOptions { WriteIndented = true }), token);
                return Task.CompletedTask;
            }, token); return;
        }
        if (key is (Key)'w' or Key.W)
        {
            var path = await PromptOnUiAsync("New JSON export file:", token);
            if (string.IsNullOrWhiteSpace(path)) return;
            await MutateAsync(null, () => Workspace.ExportToFileAsync(chat, path, token), token);
            SetFooter($"Exported to {path}"); return;
        }
        if (key is (Key)'s' or Key.S)
        {
            var name = await PromptOnUiAsync("New chat name:", token);
            if (string.IsNullOrWhiteSpace(name)) return;
            await MutateAsync(chat.StateId, async () => { await Workspace.RenameChatAsync(chat, name, token); }, token);
        }
        else if (key is (Key)'x' or Key.X)
            await MutateAsync(chat.StateId, async () => { await Workspace.SetArchivedAsync(chat, !chat.Archived, token); }, token);
        else if (key is (Key)'h' or Key.H)
            await MutateAsync(chat.StateId, async () => { await new CliConversationPersistence(chat.StateId, chat.ProjectId).LoadStateAsync(); }, token);
        else
        {
            if (!await ConfirmDetailsAndWaitAsync("Delete chat", $"{chat.Name}\n{chat.StateId}\n\nPermanently remove this chat and its saved history/recovery evidence? Project files are preserved.", "Delete", token)) return;
            await MutateAsync(null, async () =>
            {
                if (IsActiveChat?.Invoke(chat.StateId) == true) throw new InvalidOperationException("Open another chat before deleting this active conversation.");
                await Workspace.DeleteChatAsync(chat, token);
            }, token);
        }
        Refresh();
    }
    private void ShowRecoveryHistory(CliChat chat, int offset, CancellationToken token)
    {
        var page = (CliRecoveryArchivePage)Workspace.RecoveryArchive(chat, offset: offset);
        var actions = new List<(string Title, Action Handler)>();
        if (page.Offset > 0) actions.Add(("Newer", () => RunAction(next => { ShowRecoveryHistory(chat, Math.Max(0, offset - 50), next); return Task.CompletedTask; })));
        if (page.HasMore) actions.Add(("Older", () => RunAction(next => { ShowRecoveryHistory(chat, offset + 50, next); return Task.CompletedTask; })));
        ShowDetailsOnUi("Recovery archive", JsonSerializer.Serialize(page, new JsonSerializerOptions { WriteIndented = true }), token, actions);
    }
}
