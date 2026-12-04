using Android.App;
using Android.Content;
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
                var row = Card(Label(command.Text, 14, Accent, bold: true), Label(Loc.Text(command.Description), 12, Muted));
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

    private async Task SubmitChatCommandAsync(ICompanionClient client, CompanionChat chat, string text, EditText? composer,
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
            ShowCommandHelp(parsed.Command == ComposerCommand.Unknown ? Loc.Format("Unknown command: {0}", parsed.Argument) : null);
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
                    status.Text = created.Error ?? Loc.Text("The PC could not create the chat.");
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
                using var choices = Dialog();
                choices.SetTitle(Loc.Text("Resume a goal"));
                choices.SetItems(reply.Goals.Select(item => item.Title).ToArray(), (_, selected) =>
                    _ = SubmitChatCommandAsync(client, chat, text, null, id, send, status, token, resetHistory,
                        reply.Goals[selected.Which].Id));
                choices.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
                choices.Show();
            }
            else ShowChatWork(reply.Goals, reply.Tasks ?? [], token, outcome =>
                _ = SubmitChatCommandAsync(client, chat, "/goal " + outcome, null, Guid.NewGuid(), send, status, token, resetHistory));
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            if (!token.IsCancellationRequested) status.Text = Loc.Text("Could not confirm the command. Try again.");
        }
        finally
        {
            if (!token.IsCancellationRequested) send.Enabled = true;
        }
    }

    private async Task<bool> ConfirmClearAsync(CancellationToken token)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var builder = Dialog();
        builder.SetTitle(Loc.Text("Clear chat?"));
        builder.SetMessage(Loc.Text("Clear this chat’s messages, queue, and working checklist. A running task will stop."));
        builder.SetNegativeButton(Loc.Text("Cancel"), (_, _) => result.TrySetResult(false));
        builder.SetPositiveButton(Loc.Text("Clear chat"), (_, _) => result.TrySetResult(true));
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
            AddSpaced(rows, Card(Label(command.Text, 14, Accent, bold: true), Label(Loc.Text(command.Description), 13, Muted)));
        AddSpaced(rows, Label(Loc.Text("Use // to send a message that starts with a slash."), 13, Muted));
        ShowChatPanel(Loc.Text("Slash commands"), rows);
    }

    private void ShowChatWork(IReadOnlyList<CompanionGoal> goals, IReadOnlyList<CompanionWorkItem> checklist,
        CancellationToken token, Action<string> start)
    {
        var rows = Column();
        var outcome = Field(Loc.Text("Outcome for the bot to achieve"), "");
        var achieve = ActionButton(Loc.Text("Achieve goal"), primary: true);
        var actions = Card(outcome, achieve);
        AddSpaced(rows, actions);
        if (goals.Count == 0) AddSpaced(rows, Label(Loc.Text("No saved goals"), 14, Muted));
        foreach (var goal in goals)
        {
            var card = Card(Label(goal.Title, 16, bold: true), Label($"{StateLabel(goal.Status)} · {goal.Progress}", 13, Accent));
            if (!string.IsNullOrWhiteSpace(goal.Outcome) && goal.Outcome != goal.Title) card.AddView(Label(goal.Outcome, 14));
            if (goal.Blocker != null) card.AddView(Label(goal.Blocker, 13, Amber));
            foreach (var item in goal.Tasks) card.AddView(WorkItem(item));
            if (goal.Criteria is { Count: > 0 } criteria)
            {
                AddSpaced(card, Label(Loc.Text("Success criteria"), 14, bold: true));
                foreach (var item in criteria) card.AddView(WorkItem(item));
            }
            AddSpaced(rows, card);
        }
        if (checklist.Count != 0)
        {
            var card = Card(Label(Loc.Text("Working checklist"), 16, bold: true));
            foreach (var item in checklist) card.AddView(WorkItem(item));
            AddSpaced(rows, card);
        }
        var dialog = ShowChatPanel(Loc.Text("Goals and tasks"), rows);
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
        var label = StateLabel(item.Status);
        return string.IsNullOrWhiteSpace(item.Details)
            ? Label($"{item.Title} · {label}", 13, Muted)
            : Label($"{item.Title} · {label}\n{item.Details}", 13, Muted);
    }

    private AlertDialog ShowChatPanel(string title, LinearLayout layout)
    {
        layout.SetPadding(Dp(16), 0, Dp(16), Dp(8));
        var scroll = new ScrollView(this);
        scroll.AddView(layout);
        using var dialog = Dialog();
        dialog.SetTitle(title);
        dialog.SetView(scroll);
        dialog.SetPositiveButton(Loc.Text("Done"), (_, _) => { });
        return dialog.Show()!;
    }

    private void ShowChatManagement(ICompanionClient client, CompanionChat chat, TextView status, CancellationToken token,
        Action onChanged)
    {
        if (token.IsCancellationRequested) return;
        var actions = new[] { Loc.Text("Rename"), chat.Pinned ? Loc.Text("Unpin") : Loc.Text("Pin to top"), Loc.Text("Move up"), Loc.Text("Move down"), Loc.Text("Delete chat") };
        using var builder = Dialog();
        builder.SetTitle(chat.Title);
        builder.SetItems(actions, (_, item) =>
        {
            switch (item.Which)
            {
                case 0:
                    var title = Field(Loc.Text("Chat name"), chat.Title);
                    using (var rename = Dialog())
                    {
                        rename.SetTitle(Loc.Text("Rename chat"));
                        rename.SetView(title);
                        rename.SetPositiveButton(Loc.Text("Save"), (_, _) => _ = ChangeAsync("rename-chat", title.Text?.Trim()));
                        rename.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
                        rename.Show();
                    }
                    break;
                case 1: _ = ChangeAsync("pin-chat", chat.Pinned ? "unpin" : "pin"); break;
                case 2: _ = ChangeAsync("move-chat", "up"); break;
                case 3: _ = ChangeAsync("move-chat", "down"); break;
                case 4:
                    using (var confirm = Dialog())
                    {
                        confirm.SetTitle(Loc.Text("Delete chat?"));
                        confirm.SetMessage(Loc.Text("Delete this chat, its messages, and its goals?"));
                        confirm.SetPositiveButton(Loc.Text("Delete"), (_, _) => _ = ChangeAsync("delete-chat", null));
                        confirm.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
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
                if (!token.IsCancellationRequested) status.Text = Loc.Text("Could not confirm the chat change.");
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

    private async Task ShowResponseSettingsAsync(ICompanionClient client, CompanionChatKey chat, TextView status,
        CancellationToken token, string? field = null, string? value = null)
    {
        if (token.IsCancellationRequested) return;
        try
        {
            var reply = await client.RequestAsync(new("chat-preferences", chat, Text: field, Value: value), token);
            if (token.IsCancellationRequested) return;
            if (reply.ChatPreferences is not { } preferences)
            {
                status.Text = reply.Error ?? Loc.Text("Response settings are unavailable.");
                return;
            }
            var rows = Column();
            if (!string.IsNullOrEmpty(preferences.Model))
                AddSpaced(rows, Label(preferences.Model, 14, Muted));
            var verbosity = ActionButton(Loc.Format("Verbosity · {0}", VerbosityLabel(preferences.Verbosity)));
            var effort = ActionButton(Loc.Format("Thinking effort · {0}", preferences.Effort ?? Loc.Text("Provider default")));
            AddSpaced(rows, verbosity);
            AddSpaced(rows, effort);
            var dialog = ShowChatPanel(Loc.Text("Response settings"), rows);
            var levels = preferences.VerbosityOptions.ToArray();
            verbosity.Click += (_, _) => Choose(Loc.Text("Verbosity"), "verbosity", levels, levels.Select(VerbosityLabel).ToArray(), false);
            string[] efforts = [Loc.Text("Provider default"), .. preferences.EffortLevels];
            effort.Click += (_, _) => Choose(Loc.Text("Thinking effort"), "effort", efforts, efforts, true);
            if (preferences.SafeModeEnabled is { } safeModeEnabled)
            {
                var safeMode = ActionButton(Loc.Text(safeModeEnabled ? "Safe mode: On" : "Safe mode: Off"));
                AddSpaced(rows, safeMode);
                safeMode.Click += (_, _) =>
                {
                    if (token.IsCancellationRequested) return;
                    dialog.Dismiss();
                    if (!safeModeEnabled)
                    {
                        _ = ShowResponseSettingsAsync(client, chat, status, token, "safe-mode", "on");
                        return;
                    }
                    ConfirmSafeModeOff(() => _ = ShowResponseSettingsAsync(client, chat, status, token, "safe-mode", "confirmed-off"));
                };
            }

            // The PC is sent the choice itself; the person reads its label.
            void Choose(string title, string setting, string[] choices, string[] labels, bool firstIsDefault)
            {
                dialog.Dismiss();
                using var options = Dialog();
                options.SetTitle(title);
                options.SetItems(labels, (_, item) =>
                    _ = ShowResponseSettingsAsync(client, chat, status, token, setting,
                        firstIsDefault && item.Which == 0 ? null : choices[item.Which]));
                options.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
                options.Show();
            }
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            if (!token.IsCancellationRequested) status.Text = Loc.Text("Could not reach the PC’s response settings.");
        }
    }

    private void ConfirmSafeModeOff(Action confirmed)
    {
        using var agreement = Dialog();
        agreement.SetTitle(Loc.Text("Turn off Safe mode?"));
        agreement.SetMessage(string.Join("\n\n", SafeModeAgreement.Description, SafeModeAgreement.Warning, SafeModeAgreement.Timing));
        agreement.SetNegativeButton(Loc.Text("Keep Safe mode on"), (_, _) => { });
        agreement.SetPositiveButton(Loc.Text("I agree — turn off Safe mode"), (_, _) => confirmed());
        agreement.SetNeutralButton(Loc.Text("Read PersonaBot’s Terms of Use"), (_, _) =>
        {
            using var terms = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(SafeModeAgreement.TermsUrl));
            try { StartActivity(terms); }
            catch (ActivityNotFoundException) { Toast.MakeText(this, SafeModeAgreement.TermsUrl, ToastLength.Long)?.Show(); }
        });
        agreement.Show();
    }
}
