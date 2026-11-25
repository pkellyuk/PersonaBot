using Android.App;
using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private readonly Dictionary<(string Machine, string Persona), Guid> _newChatRequests = [];
    private bool _creatingChat;

    private void ChooseNewChat(CompanionClient client, Button button, TextView status, CancellationToken token)
    {
        if (_creatingChat || token.IsCancellationRequested) return;
        var machines = _machines.ToArray();
        var bots = _bots.ToArray();
        if (machines.Length == 0 || bots.Length == 0) return;
        void ChooseMachine(CompanionBot bot)
        {
            if (token.IsCancellationRequested) return;
            if (machines.Length == 1) { _ = CreateChatAsync(client, bot, machines[0], button, status, token); return; }
            using var dialog = new AlertDialog.Builder(this);
            dialog.SetTitle("Choose a VM");
            dialog.SetItems(machines.Select(machine => machine.Name).ToArray(), (_, choice) =>
                _ = CreateChatAsync(client, bot, machines[choice.Which], button, status, token));
            dialog.SetNegativeButton("Cancel", (_, _) => { });
            dialog.Show();
        }
        if (bots.FirstOrDefault(bot => bot.Id == _botId) is { } selected) ChooseMachine(selected);
        else
        {
            using var dialog = new AlertDialog.Builder(this);
            dialog.SetTitle("Choose a bot");
            dialog.SetItems(bots.Select(bot => bot.Name).ToArray(), (_, choice) => ChooseMachine(bots[choice.Which]));
            dialog.SetNegativeButton("Cancel", (_, _) => { });
            dialog.Show();
        }
    }

    private async Task CreateChatAsync(CompanionClient client, CompanionBot bot, CompanionMachine machine,
        Button button, TextView status, CancellationToken token)
    {
        if (_creatingChat || token.IsCancellationRequested) return;
        var target = (machine.Id, bot.Id);
        if (!_newChatRequests.TryGetValue(target, out var id)) _newChatRequests[target] = id = Guid.NewGuid();
        _creatingChat = true;
        button.Enabled = false;
        button.Text = "Creating chat…";
        try
        {
            var reply = await client.RequestAsync(new("new-chat", MachineId: machine.Id, PersonaId: bot.Id, MessageId: id), token);
            if (token.IsCancellationRequested) return;
            if (reply.CreatedChat is not { } chat)
            {
                status.Text = reply.Error ?? "The PC could not create the chat.";
                return;
            }
            _newChatRequests.Remove(target);
            if (!_chats.Any(existing => existing.Key == chat.Key)) _chats = [.. _chats, chat];
            OpenChat(chat);
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            if (!token.IsCancellationRequested) status.Text = "Could not confirm creation. Tap New chat again to retry.";
        }
        finally
        {
            _creatingChat = false;
            if (!token.IsCancellationRequested)
            {
                button.Text = "+ New chat";
                button.Enabled = _supportsNewChat;
            }
        }
    }

    private Action<IReadOnlyList<CompanionQueuedMessage>?> BuildChatQueue(CompanionClient client, CompanionChatKey chat,
        TextView status, CancellationToken token)
    {
        var toggle = ActionButton("Queue");
        toggle.Visibility = ViewStates.Gone;
        AddSpaced(_body, toggle);
        IReadOnlyList<CompanionQueuedMessage> current = [];
        var removed = new HashSet<string>();
        var cancelling = new HashSet<string>();
        LinearLayout? rows = null;
        TextView? error = null;

        void DrawRows()
        {
            if (rows == null) return;
            rows.RemoveAllViews();
            if (current.Count == 0) rows.AddView(Label("No messages waiting.", 15, Muted));
            foreach (var item in current)
            {
                var row = new LinearLayout(this);
                row.SetGravity(GravityFlags.CenterVertical);
                var preview = Label(item.HasAttachments ? item.Preview + " · Attachment" : item.Preview, 14);
                row.AddView(preview, new LinearLayout.LayoutParams(0, -2, 1) { RightMargin = Dp(8) });
                var cancel = ActionButton("Cancel");
                cancel.ContentDescription = $"Cancel queued message {item.Preview}";
                cancel.Enabled = !cancelling.Contains(item.Id);
                row.AddView(cancel, new LinearLayout.LayoutParams(-2, Dp(44)));
                cancel.Click += async (_, _) =>
                {
                    if (!cancelling.Add(item.Id)) return;
                    cancel.Enabled = false;
                    if (error != null) error.Text = "";
                    try
                    {
                        var reply = await client.RequestAsync(new("cancel-queued", chat, QueueId: item.Id), token);
                        if (token.IsCancellationRequested) return;
                        if (reply.Queue != null && !reply.Queue.Any(queued => queued.Id == item.Id)) removed.Add(item.Id);
                        Update(reply.Queue ?? current);
                        if (reply.Error != null) SetError(reply.Error);
                    }
                    catch (Exception ex) when (IsConnectionFailure(ex))
                    {
                        if (!token.IsCancellationRequested) SetError("Could not confirm cancellation. Check the queue and try again.");
                    }
                    finally
                    {
                        cancelling.Remove(item.Id);
                        if (!token.IsCancellationRequested) DrawRows();
                    }
                };
                AddSpaced(rows, row);
            }
        }

        void SetError(string message)
        {
            if (error != null) error.Text = message;
            else status.Text = message;
        }

        void Update(IReadOnlyList<CompanionQueuedMessage>? queue)
        {
            var next = (queue ?? []).Where(item => !removed.Contains(item.Id)).ToArray();
            if (current.SequenceEqual(next)) return;
            current = next;
            toggle.Visibility = current.Count == 0 ? ViewStates.Gone : ViewStates.Visible;
            toggle.Text = current.Count == 1 ? "Queue · 1 waiting" : $"Queue · {current.Count} waiting";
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
            using var builder = new AlertDialog.Builder(this);
            builder.SetTitle("Message queue");
            builder.SetView(scroll);
            builder.SetPositiveButton("Done", (_, _) => { });
            var dialog = builder.Create()!;
            var registration = token.Register(() => RunOnUiThread(dialog.Dismiss));
            dialog.DismissEvent += (_, _) => { registration.Dispose(); rows = null; error = null; };
            DrawRows();
            dialog.Show();
        };
        return Update;
    }
}
