using Android.App;
using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private bool _creatingChat => _pcChatState.CreatingChat;

    private void ChooseNewChat(ICompanionClient client, Button button, TextView status, CancellationToken token)
    {
        if (_creatingChat || token.IsCancellationRequested) return;
        var machines = _machines.ToArray();
        var bots = _bots.ToArray();
        if (machines.Length == 0 || bots.Length == 0) return;
        void ChooseMachine(CompanionBot bot)
        {
            if (token.IsCancellationRequested) return;
            if (machines.Length == 1) { _ = CreateChatAsync(client, bot, machines[0], button, status, token); return; }
            using var dialog = Dialog();
            dialog.SetTitle(Loc.Text("Choose a VM"));
            dialog.SetItems(machines.Select(machine => machine.Name).ToArray(), (_, choice) =>
                _ = CreateChatAsync(client, bot, machines[choice.Which], button, status, token));
            dialog.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
            dialog.Show();
        }
        if (bots.FirstOrDefault(bot => bot.Id == _botId) is { } selected) ChooseMachine(selected);
        else
        {
            using var dialog = Dialog();
            dialog.SetTitle(Loc.Text("Choose a bot"));
            dialog.SetItems(bots.Select(bot => bot.Name).ToArray(), (_, choice) => ChooseMachine(bots[choice.Which]));
            dialog.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
            dialog.Show();
        }
    }

    private async Task CreateChatAsync(ICompanionClient client, CompanionBot bot, CompanionMachine machine,
        Button button, TextView status, CancellationToken token)
    {
        var state = _pcChatState;
        if (state.CreatingChat || token.IsCancellationRequested) return;
        var target = (machine.Id, bot.Id);
        if (!state.NewChatRequests.TryGetValue(target, out var id)) state.NewChatRequests[target] = id = Guid.NewGuid();
        state.CreatingChat = true;
        button.Enabled = false;
        button.Text = Loc.Text("Creating chat…");
        try
        {
            var reply = await client.RequestAsync(new("new-chat", MachineId: machine.Id, PersonaId: bot.Id, MessageId: id), token);
            if (token.IsCancellationRequested) return;
            if (reply.CreatedChat is not { } chat)
            {
                status.Text = reply.Error ?? Loc.Text("The PC could not create the chat.");
                return;
            }
            state.NewChatRequests.Remove(target);
            if (!_chats.Any(existing => existing.Key == chat.Key)) _chats = [.. _chats, chat];
            OpenChat(chat);
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            if (!token.IsCancellationRequested) status.Text = Loc.Text("Could not confirm creation. Tap New chat again to retry.");
        }
        finally
        {
            state.CreatingChat = false;
            if (!token.IsCancellationRequested)
            {
                button.Text = Loc.Text("+ New chat");
                button.Enabled = _supportsNewChat;
            }
        }
    }

    private Action<IReadOnlyList<CompanionQueuedMessage>?, bool> BuildChatQueue(ICompanionClient client, CompanionChatKey chat,
        TextView status, CancellationToken token)
    {
        var toggle = ActionButton(Loc.Text("Queue"));
        toggle.Visibility = ViewStates.Gone;
        AddSpaced(_body, toggle);
        IReadOnlyList<CompanionQueuedMessage> current = [];
        var removed = new HashSet<string>();
        var changing = false;
        var canRunImmediately = false;
        LinearLayout? rows = null;
        TextView? error = null;

        void DrawRows()
        {
            if (rows == null) return;
            rows.RemoveAllViews();
            if (current.Count == 0) rows.AddView(Label(Loc.Text("No messages waiting."), 15, Muted));
            foreach (var item in current)
            {
                var row = Column();
                var preview = Label(item.HasAttachments ? Loc.Format("{0} · Attachment", item.Preview) : item.Preview, 14);
                row.AddView(preview);
                var actions = new LinearLayout(this);
                var cancel = ActionButton(Loc.Text("Cancel"));
                cancel.ContentDescription = Loc.Format("Cancel queued message {0}", item.Preview);
                cancel.Enabled = !changing;
                actions.AddView(cancel, new LinearLayout.LayoutParams(0, -2, 1));
                cancel.Click += async (_, _) => await ChangeQueueAsync(item, immediate: false);
                if (canRunImmediately)
                {
                    var immediate = ActionButton(Loc.Text("Immediate"), primary: true);
                    immediate.Enabled = !changing;
                    immediate.Click += async (_, _) => await ChangeQueueAsync(item, immediate: true);
                    actions.AddView(immediate, new LinearLayout.LayoutParams(0, -2, 1) { LeftMargin = Dp(6) });
                }
                AddSpaced(row, actions, 4);
                AddSpaced(rows, row);
            }
        }

        void SetError(string message)
        {
            if (error != null) error.Text = message;
            else status.Text = message;
        }

        async Task ChangeQueueAsync(CompanionQueuedMessage item, bool immediate)
        {
            if (changing) return;
            changing = true;
            DrawRows();
            if (error != null) error.Text = "";
            try
            {
                var reply = await client.RequestAsync(new(immediate ? "immediate-queued" : "cancel-queued", chat, QueueId: item.Id), token);
                if (token.IsCancellationRequested) return;
                if (reply.Queue != null && !reply.Queue.Any(queued => queued.Id == item.Id)) removed.Add(item.Id);
                Update(reply.Queue ?? current, canRunImmediately);
                if (reply.Error != null) SetError(reply.Error);
            }
            catch (Exception ex) when (IsConnectionFailure(ex))
            {
                if (!token.IsCancellationRequested) SetError(immediate
                    ? Loc.Text("Could not confirm that the queued message will run next.")
                    : Loc.Text("Could not confirm cancellation. Check the queue and try again."));
            }
            finally
            {
                changing = false;
                if (!token.IsCancellationRequested) DrawRows();
            }
        }

        void Update(IReadOnlyList<CompanionQueuedMessage>? queue, bool supportsImmediate)
        {
            var next = (queue ?? []).Where(item => !removed.Contains(item.Id)).ToArray();
            if (canRunImmediately == supportsImmediate && current.SequenceEqual(next)) return;
            canRunImmediately = supportsImmediate;
            current = next;
            toggle.Visibility = current.Count == 0 ? ViewStates.Gone : ViewStates.Visible;
            toggle.Text = current.Count == 1 ? Loc.Text("Queue · 1 waiting") : Loc.Format("Queue · {0} waiting", current.Count);
            DrawRows();
        }

        toggle.Click += (_, _) =>
        {
            if (token.IsCancellationRequested) return;
            var panel = Column();
            panel.SetPadding(Dp(18), 0, Dp(18), Dp(12));
            error = Label("", 13, Amber);
            panel.AddView(error);
            rows = Column();
            panel.AddView(rows);
            var scroll = new ScrollView(this);
            scroll.AddView(panel);
            using var builder = Dialog();
            builder.SetTitle(Loc.Text("Message queue"));
            builder.SetView(scroll);
            builder.SetPositiveButton(Loc.Text("Done"), (_, _) => { });
            var dialog = builder.Create()!;
            var registration = token.Register(() => RunOnUiThread(dialog.Dismiss));
            dialog.DismissEvent += (_, _) => { registration.Dispose(); rows = null; error = null; };
            DrawRows();
            dialog.Show();
        };
        return Update;
    }
}
