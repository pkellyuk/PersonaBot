using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

/// <summary>Human goal management over the shared transactional tracking service.</summary>
internal sealed class GoalsPage() : WorkspaceListPage("goals", "Local goals")
{
    private sealed record GoalTag(string ProjectId, TrackedGoal Goal);
    private string? _projectId;
    internal void SetProject(string? projectId) { _projectId = projectId; Refresh(); }
    internal Func<string, string, CancellationToken, Task>? FocusRequested { get; set; }
    protected override Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
    {
        var service = new CliGoalService();
        var projectId = _projectId;
        var rows = Workspace.Projects().Where(project => projectId == null || project.Id == projectId).SelectMany(project => service.List(project.Id).Select(header => new PageListItem(
            $"[{header.Goal.Status}] {project.Name}: {header.Goal.Title} — {header.Progress.Describe()}", new GoalTag(project.Id, header.Goal)))).ToList();
        return Task.FromResult(rows.Count == 0 ? [new PageListItem("No goals here. Choose Actions > New goal to create one in a project and working folder.")] : rows);
    }
    protected override string BuildFooter() => $"{(_projectId == null ? "All local projects" : "Selected local project")} · Actions manages goals and changes the project filter.";
    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        if (args.KeyEvent.IsCtrl || args.KeyEvent.IsAlt || (args.KeyEvent.Key & (Key.CtrlMask | Key.AltMask)) != 0) return;
        var key = args.KeyEvent.Key == Key.Enter ? 'v' : char.ToLowerInvariant((char)((uint)args.KeyEvent.Key & 0xffff));
        if (!"vasimkjhfcyboxdnu".Contains(key)) return;
        var selected = SelectedItem?.Tag as GoalTag;
        args.Handled = true;
        if (key == 'u') { SetProject(null); return; }
        RunAction(async token =>
        {
            var service = new CliGoalService(); var tracking = service.Tracking;
            if (key == 'n')
            {
                var project = _projectId ?? await PromptOnUiAsync("Project id or exact name:", token);
                if (string.IsNullOrWhiteSpace(project)) return;
                var resolved = Workspace.ResolveProject(project);
                var description = await PromptOnUiAsync($"New goal in {resolved.Name}:", token);
                if (string.IsNullOrWhiteSpace(description)) return;
                var folder = await PromptOnUiAsync("Explicit existing working folder:", token);
                if (string.IsNullOrWhiteSpace(folder)) return;
                await MutateAsync(null, () => { service.Create(resolved.Id, description, folder); return Task.CompletedTask; }, token);
                Refresh(); return;
            }
            if (selected == null) throw new InvalidOperationException("Select a local goal first.");
            var caller = service.Caller(selected.ProjectId); var id = selected.Goal.Id;
            if (key == 'v') { ShowDetailsOnUi("Goal, tasks, criteria and gate", JsonSerializer.Serialize(service.Show(selected.ProjectId, id), CliGoalCommand.Json), token); return; }
            if (key == 'h') { ShowDetailsOnUi("Goal journal", JsonSerializer.Serialize(tracking.ReadJournal(caller, id, 100), CliGoalCommand.Json), token); return; }
            Func<Task> action;
            var refreshAfterAction = true;
            switch (key)
            {
                case 'a':
                    var task = await PromptOnUiAsync("Task description:", token); if (string.IsNullOrWhiteSpace(task)) return;
                    var dependencies = await PromptOnUiAsync("Depends on task ids (comma separated, empty for none):", token); if (dependencies == null) return;
                    action = () => { tracking.AddTask(caller, id, task, dependsOn: dependencies.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)); return Task.CompletedTask; }; break;
                case 's':
                    var taskRef = await PromptOnUiAsync("Task id (e.g. T1):", token); if (string.IsNullOrWhiteSpace(taskRef)) return;
                    var statusText = await ChooseOnUiAsync("Task status", Enum.GetNames<GoalTaskStatus>(), token); if (string.IsNullOrWhiteSpace(statusText)) return;
                    var status = CliGoalService.EnumValue<GoalTaskStatus>(statusText);
                    var evidence = await PromptOnUiAsync(status == GoalTaskStatus.Blocked ? "Blocked reason:" : "Evidence / note:", token); if (evidence == null) return;
                    action = () => { tracking.SetTaskStatus(caller, id, taskRef, status, note: evidence, evidence: evidence, blockedReason: evidence); return Task.CompletedTask; }; break;
                case 'i':
                    var criterion = await PromptOnUiAsync("Success criterion:", token); if (string.IsNullOrWhiteSpace(criterion)) return;
                    var proofText = await ChooseOnUiAsync("Required proof", Enum.GetNames<GoalProofKind>(), token); if (string.IsNullOrWhiteSpace(proofText)) return;
                    var proof = CliGoalService.EnumValue<GoalProofKind>(proofText);
                    var command = await PromptOnUiAsync("Check command (empty for no command):", token); if (command == null) return;
                    action = () => { tracking.AddCriterion(caller, id, new GoalCriterionDraft { Description = criterion, RequiredProof = proof, CheckCommand = command }); return Task.CompletedTask; }; break;
                case 'm':
                    var criterionRef = await PromptOnUiAsync("Criterion id to confirm as HUMAN (e.g. C1):", token); if (string.IsNullOrWhiteSpace(criterionRef)) return;
                    var confirmedEvidence = await PromptOnUiAsync("Human evidence:", token); if (string.IsNullOrWhiteSpace(confirmedEvidence)) return;
                    if (!await ConfirmDetailsAndWaitAsync("Confirm human evidence", $"Goal {id}; criterion {criterionRef}\n\n{confirmedEvidence}", "Confirm", token)) return;
                    action = () => { tracking.SetCriterionStatus(caller, id, criterionRef, GoalCriterionStatus.Met, confirmedEvidence); return Task.CompletedTask; }; break;
                case 'k':
                    action = async () =>
                    {
                        var declined = false;
                        try
                        {
                            var outcomes = await tracking.RunChecksAsync(caller, id, null, new ShellGoalCheckRunner(), async (cmd, folder) =>
                            {
                                if (!await ConfirmDetailsAndWaitAsync("Run goal check", $"Folder: {folder}\n\nCommand:\n{cmd}", "Run check", token))
                                {
                                    declined = true;
                                    throw new OperationCanceledException(token);
                                }
                            }, token);
                            ShowDetailsOnUi("Check results", JsonSerializer.Serialize(outcomes, CliGoalCommand.Json), token);
                        }
                        catch (OperationCanceledException) when (declined && !token.IsCancellationRequested)
                        {
                            refreshAfterAction = false;
                            SetFooter("Checks cancelled.");
                        }
                    }; break;
                case 'j':
                    var note = await PromptOnUiAsync("Journal note:", token); if (string.IsNullOrWhiteSpace(note)) return;
                    action = () => { tracking.AppendJournal(caller, id, GoalJournalKinds.Note, note); return Task.CompletedTask; }; break;
                case 'f': action = () => (FocusRequested ?? throw new InvalidOperationException("Goal focus is still initializing."))(selected.ProjectId, id, token); break;
                case 'c':
                    if (!await ConfirmDetailsAndWaitAsync("Complete goal as human", JsonSerializer.Serialize(service.Show(selected.ProjectId, id), CliGoalCommand.Json), "Complete", token)) return;
                    action = () => { tracking.RequestCompletion(caller, id, "Completed from the CLI Goals page."); return Task.CompletedTask; }; break;
                case 'y':
                    if (!await ConfirmDetailsAndWaitAsync("Accept goal review", JsonSerializer.Serialize(service.Show(selected.ProjectId, id), CliGoalCommand.Json), "Accept", token)) return;
                    action = () => { tracking.AcceptReview(caller, id); return Task.CompletedTask; }; break;
                case 'b':
                    var comment = await PromptOnUiAsync("Send back for more work, with comment:", token); if (string.IsNullOrWhiteSpace(comment)) return;
                    action = () => { tracking.SendBackReview(caller, id, comment); return Task.CompletedTask; }; break;
                case 'o': action = () => { tracking.SetGoalStatus(caller, id, GoalStatus.Active); return Task.CompletedTask; }; break;
                case 'x':
                    var reason = await PromptOnUiAsync("Cancellation reason:", token); if (string.IsNullOrWhiteSpace(reason)) return;
                    action = () => { tracking.SetGoalStatus(caller, id, GoalStatus.Cancelled, reason); return Task.CompletedTask; }; break;
                default:
                    if (!await ConfirmDetailsAndWaitAsync("Delete goal", $"Goal {id}\n\nPermanently delete this goal and its tracking history? Working files are preserved.", "Delete", token)) return;
                    action = () => { tracking.DeleteGoal(caller, id); return Task.CompletedTask; }; break;
            }
            await MutateAsync(null, action, token);
            if (refreshAfterAction) Refresh();
        });
    }
}
