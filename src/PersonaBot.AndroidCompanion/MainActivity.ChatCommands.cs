using Android.App;
using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private ScrollView BuildCommandSuggestions(EditText composer, CancellationToken token)
    {
        var rows = Column();
        var scroll = new ScrollView(this) { Visibility = ViewStates.Gone };
        scroll.LayoutParameters = new LinearLayout.LayoutParams(-1, Dp(94));
        scroll.AddView(rows);
        string? completed = null;
        void Refresh()
        {
            var text = composer.Text;
            var commands = text == completed || token.IsCancellationRequested ? [] : ComposerCommands.Suggest(text);
            rows.RemoveAllViews();
            scroll.Visibility = commands.Count == 0 ? ViewStates.Gone : ViewStates.Visible;
            foreach (var command in commands)
            {
                var row = Card(Label(command.Text, 14, Teal, bold: true), Label(command.Description, 12, Muted));
                row.Clickable = row.Focusable = true;
                row.Click += (_, _) =>
                {
                    completed = command.Command == ComposerCommand.AchieveGoal ? "/goal " : command.Text;
                    composer.Text = completed;
                    composer.SetSelection(completed.Length);
                };
                AddSpaced(rows, row);
            }
        }
        composer.TextChanged += (_, _) => Refresh();
        Refresh();
        return scroll;
    }

    private async Task SubmitChatCommandAsync(CompanionClient client, CompanionChat chat, string text, EditText? composer,
        Guid id, Button send, TextView status, CancellationToken token, Action resetHistory, string? goal = null)
    {
        if (ComposerCommands.Parse(text) is not { } parsed) return;
        if (composer != null) HideKeyboard(composer);
        void Accept()
        {
            if (composer != null && composer.Text?.Trim() == text) composer.Text = "";
            if (composer != null) _pending.Remove(chat.Key);
        }
        if (parsed.Command is ComposerCommand.Help or ComposerCommand.Unknown)
        {
            Accept();
            ShowCommandHelp(parsed.Command == ComposerCommand.Unknown ? $"Unknown command: {parsed.Argument}" : null);
            return;
        }
        if (parsed.Command == ComposerCommand.Clear && !await ConfirmClearAsync(token)) return;
        if (token.IsCancellationRequested) return;
        send.Enabled = false;
        try
        {
            if (parsed.Command == ComposerCommand.New)
            {
                var created = await client.RequestAsync(new("new-chat", MachineId: chat.Key.MachineId,
                    PersonaId: chat.Key.PersonaId, MessageId: id), token);
                if (token.IsCancellationRequested) return;
                if (created.CreatedChat is not { } newChat)
                {
                    status.Text = created.Error ?? "The PC could not create the chat.";
                    return;
                }
                Accept();
                if (!_chats.Any(item => item.Key == newChat.Key)) _chats = [.. _chats, newChat];
                OpenChat(newChat);
                return;
            }
            var reply = await client.RequestAsync(new("chat-command", chat.Key, Text: text, MessageId: id, GoalId: goal), token);
            if (token.IsCancellationRequested) return;
            if (reply.Error is { } error) { status.Text = error; return; }
            Accept();
            if (parsed.Command == ComposerCommand.Clear) resetHistory();
            if (reply.Notice != null) status.Text = reply.Notice;
            if (reply.Goals == null) return;
            if (parsed.Command == ComposerCommand.ResumeGoal && goal == null)
            {
                using var choices = new AlertDialog.Builder(this);
                choices.SetTitle("Resume a goal");
                choices.SetItems(reply.Goals.Select(item => item.Title).ToArray(), (_, selected) =>
                    _ = SubmitChatCommandAsync(client, chat, text, null, id, send, status, token, resetHistory,
                        reply.Goals[selected.Which].Id));
                choices.SetNegativeButton("Cancel", (_, _) => { });
                choices.Show();
            }
            else ShowChatWork(reply.Goals, reply.Tasks ?? [], token, outcome =>
                _ = SubmitChatCommandAsync(client, chat, "/goal " + outcome, null, Guid.NewGuid(), send, status, token, resetHistory));
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            if (!token.IsCancellationRequested) status.Text = "Could not confirm the command. Try again.";
        }
        finally
        {
            if (!token.IsCancellationRequested) send.Enabled = true;
        }
    }

    private async Task<bool> ConfirmClearAsync(CancellationToken token)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var builder = new AlertDialog.Builder(this);
        builder.SetTitle("Clear chat?");
        builder.SetMessage("Clear this chat’s messages, queue, and working checklist. A running task will stop.");
        builder.SetNegativeButton("Cancel", (_, _) => result.TrySetResult(false));
        builder.SetPositiveButton("Clear chat", (_, _) => result.TrySetResult(true));
        using var dialog = builder.Create()!;
        dialog.DismissEvent += (_, _) => result.TrySetResult(false);
        using var cancel = token.Register(() => RunOnUiThread(dialog.Dismiss));
        dialog.Show();
        return await result.Task;
    }

    private void ShowCommandHelp(string? error = null)
    {
        var rows = Column();
        if (error != null) AddSpaced(rows, Label(error, 14, Amber));
        foreach (var command in ComposerCommands.Entries)
            AddSpaced(rows, Card(Label(command.Text, 14, Teal, bold: true), Label(command.Description, 13, Muted)));
        AddSpaced(rows, Label("Use // to send a message that starts with a slash.", 13, Muted));
        ShowChatPanel("Slash commands", rows);
    }

    private void ShowChatWork(IReadOnlyList<CompanionGoal> goals, IReadOnlyList<CompanionWorkItem> checklist,
        CancellationToken token, Action<string> start)
    {
        var rows = Column();
        var outcome = Field("Outcome for the bot to achieve", "");
        var achieve = ActionButton("Achieve goal", primary: true);
        var actions = Card(outcome, achieve);
        AddSpaced(rows, actions);
        if (goals.Count == 0) AddSpaced(rows, Label("No saved goals", 14, Muted));
        foreach (var goal in goals)
        {
            var card = Card(Label(goal.Title, 16, bold: true), Label($"{goal.Status} · {goal.Progress}", 13, Teal));
            if (!string.IsNullOrWhiteSpace(goal.Outcome) && goal.Outcome != goal.Title) card.AddView(Label(goal.Outcome, 14));
            if (goal.Blocker != null) card.AddView(Label(goal.Blocker, 13, Amber));
            foreach (var item in goal.Tasks) card.AddView(WorkItem(item));
            if (goal.Criteria is { Count: > 0 } criteria)
            {
                AddSpaced(card, Label("Success criteria", 14, bold: true));
                foreach (var item in criteria) card.AddView(WorkItem(item));
            }
            AddSpaced(rows, card);
        }
        if (checklist.Count != 0)
        {
            var card = Card(Label("Working checklist", 16, bold: true));
            foreach (var item in checklist) card.AddView(WorkItem(item));
            AddSpaced(rows, card);
        }
        var dialog = ShowChatPanel("Goals and tasks", rows);
        achieve.Click += (_, _) =>
        {
            if (token.IsCancellationRequested || outcome.Text?.Trim() is not { Length: > 0 and <= 3_994 } text) return;
            HideKeyboard(outcome);
            dialog.Dismiss();
            start(text);
        };
    }

    private View WorkItem(CompanionWorkItem item)
    {
        var label = item.Status.Replace('_', ' ');
        return string.IsNullOrWhiteSpace(item.Details)
            ? Label($"{item.Title} · {label}", 13, Muted)
            : Label($"{item.Title} · {label}\n{item.Details}", 13, Muted);
    }

    private AlertDialog ShowChatPanel(string title, LinearLayout layout)
    {
        layout.SetPadding(Dp(16), 0, Dp(16), Dp(8));
        var scroll = new ScrollView(this);
        scroll.AddView(layout);
        using var dialog = new AlertDialog.Builder(this);
        dialog.SetTitle(title);
        dialog.SetView(scroll);
        dialog.SetPositiveButton("Done", (_, _) => { });
        return dialog.Show()!;
    }

    private void ShowChatManagement(CompanionClient client, CompanionChat chat, TextView status, CancellationToken token,
        Action onChanged)
    {
        if (token.IsCancellationRequested) return;
        var actions = new[] { "Rename", chat.Pinned ? "Unpin" : "Pin to top", "Move up", "Move down", "Delete chat" };
        using var builder = new AlertDialog.Builder(this);
        builder.SetTitle(chat.Title);
        builder.SetItems(actions, (_, item) =>
        {
            switch (item.Which)
            {
                case 0:
                    var title = Field("Chat name", chat.Title);
                    using (var rename = new AlertDialog.Builder(this))
                    {
                        rename.SetTitle("Rename chat");
                        rename.SetView(title);
                        rename.SetPositiveButton("Save", (_, _) => _ = ChangeAsync("rename-chat", title.Text?.Trim()));
                        rename.SetNegativeButton("Cancel", (_, _) => { });
                        rename.Show();
                    }
                    break;
                case 1: _ = ChangeAsync("pin-chat", chat.Pinned ? "unpin" : "pin"); break;
                case 2: _ = ChangeAsync("move-chat", "up"); break;
                case 3: _ = ChangeAsync("move-chat", "down"); break;
                case 4:
                    using (var confirm = new AlertDialog.Builder(this))
                    {
                        confirm.SetTitle("Delete chat?");
                        confirm.SetMessage("Delete this chat, its messages, and its goals?");
                        confirm.SetPositiveButton("Delete", (_, _) => _ = ChangeAsync("delete-chat", null));
                        confirm.SetNegativeButton("Cancel", (_, _) => { });
                        confirm.Show();
                    }
                    break;
            }
        });
        builder.Show();

        async Task ChangeAsync(string action, string? value)
        {
            if (token.IsCancellationRequested) return;
            try
            {
                var reply = await client.RequestAsync(new(action, chat.Key, Value: value), token);
                if (token.IsCancellationRequested) return;
                if (reply.Error is { } error)
                {
                    Toast.MakeText(this, error, ToastLength.Long)?.Show();
                    return;
                }
                if (action == "delete-chat")
                {
                    _chats = _chats.Where(item => item.Key != chat.Key).ToArray();
                    _drafts.Remove(chat.Key);
                    _pending.Remove(chat.Key);
                    _historyPositions.Remove(chat.Key);
                    _attachments.Remove(chat.Key);
                }
                else if (reply.Chats != null) ApplyChatChanges(chat.Key.MachineId, reply.Chats);
                onChanged();
            }
            catch (Exception ex) when (IsConnectionFailure(ex))
            {
                if (!token.IsCancellationRequested) status.Text = "Could not confirm the chat change.";
            }
        }
    }

    private void ApplyChatChanges(string machine, IReadOnlyList<CompanionChat> chats)
    {
        var changed = false;
        var combined = new List<CompanionChat>();
        foreach (var chat in _chats)
        {
            if (chat.Key.MachineId != machine) { combined.Add(chat); continue; }
            if (!changed) combined.AddRange(chats);
            changed = true;
        }
        if (!changed) combined.AddRange(chats);
        _chats = combined;
    }

    private async Task ShowResponseSettingsAsync(CompanionClient client, CompanionChatKey chat, TextView status,
        CancellationToken token, string? field = null, string? value = null)
    {
        if (token.IsCancellationRequested) return;
        try
        {
            var reply = await client.RequestAsync(new("chat-preferences", chat, Text: field, Value: value), token);
            if (token.IsCancellationRequested) return;
            if (reply.ChatPreferences is not { } preferences)
            {
                status.Text = reply.Error ?? "Response settings are unavailable.";
                return;
            }
            var rows = Column();
            if (!string.IsNullOrEmpty(preferences.Model))
                AddSpaced(rows, Label(preferences.Model, 14, Muted));
            var verbosity = ActionButton($"Verbosity · {preferences.Verbosity}");
            var effort = ActionButton($"Thinking effort · {preferences.Effort ?? "Provider default"}");
            AddSpaced(rows, verbosity);
            AddSpaced(rows, effort);
            var dialog = ShowChatPanel("Response settings", rows);
            verbosity.Click += (_, _) => Choose("Verbosity", "verbosity", preferences.VerbosityOptions.ToArray(), false);
            effort.Click += (_, _) => Choose("Thinking effort", "effort", ["Provider default", .. preferences.EffortLevels], true);

            void Choose(string title, string setting, string[] choices, bool firstIsDefault)
            {
                dialog.Dismiss();
                using var options = new AlertDialog.Builder(this);
                options.SetTitle(title);
                options.SetItems(choices, (_, item) =>
                    _ = ShowResponseSettingsAsync(client, chat, status, token, setting,
                        firstIsDefault && item.Which == 0 ? null : choices[item.Which]));
                options.SetNegativeButton("Cancel", (_, _) => { });
                options.Show();
            }
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            if (!token.IsCancellationRequested) status.Text = "Could not reach the PC’s response settings.";
        }
    }
}
