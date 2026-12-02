using Android.Text;
using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private void ShowActivityLog(ICompanionClient client, CancellationToken token)
    {
        _body.AddView(Label(Loc.Text("Activity log"), 26, bold: true));
        var search = Field(Loc.Text("Search bots, chats, or actions…"), "");
        search.SetSingleLine(true);
        search.SetFilters([new InputFilterLengthFilter(ActivityLogQuery.MaxSearchLength)]);
        AddSpaced(_body, search, 6);
        var filter = ActionButton(ActivityLogLabels.Status(null));
        AddSpaced(_body, filter, 6);
        var content = ScrollBody();
        var message = Label(Loc.Text("Loading…"), 14, Muted);
        content.AddView(message);
        var entries = Column();
        content.AddView(entries);
        var more = ActionButton(Loc.Text("Load more"));
        more.Visibility = ViewStates.Gone;
        AddSpaced(content, more);
        ActivityStatus? status = null;
        var count = ActivityLogQuery.PageSize;
        var loading = false;
        var retry = false;
        var supported = true;
        ActivityLogItem[] previous = [];

        filter.Click += (_, _) =>
        {
            ActivityStatus?[] options = [null, .. Enum.GetValues<ActivityStatus>().Select(item => (ActivityStatus?)item)];
            using var dialog = Dialog();
            dialog.SetTitle(Loc.Text("Activity log"));
            dialog.SetSingleChoiceItems(options.Select(ActivityLogLabels.Status).ToArray(), Array.IndexOf(options, status), (sender, args) =>
            {
                (sender as global::Android.App.AlertDialog)?.Dismiss();
                status = options[args.Which];
                filter.Text = ActivityLogLabels.Status(status);
                count = ActivityLogQuery.PageSize;
                _ = LoadAsync();
            });
            dialog.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
            dialog.Show();
        };
        search.AfterTextChanged += (_, _) => count = ActivityLogQuery.PageSize;
        more.Click += async (_, _) =>
        {
            if (!retry) count = Math.Min(count + ActivityLogQuery.PageSize, ActivityLogQuery.MaxCount);
            await LoadAsync();
        };
        if (!token.IsCancellationRequested) _ = PollAsync();

        async Task PollAsync()
        {
            try
            {
                while (!token.IsCancellationRequested && supported)
                {
                    await LoadAsync();
                    await Task.Delay(TimeSpan.FromSeconds(3), token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        async Task LoadAsync()
        {
            if (loading || token.IsCancellationRequested) return;
            var query = new ActivityLogQuery(status, search.Text ?? "", count);
            loading = true;
            more.Enabled = false;
            try
            {
                var reply = await client.RequestAsync(new("activity-log", ActivityLogQuery: query), token);
                if (token.IsCancellationRequested || query != new ActivityLogQuery(status, search.Text ?? "", count)) return;
                if (!reply.SupportsActivityLog)
                {
                    supported = false;
                    ShowError(Loc.Text("Update PersonaBot on your PC to view activity."));
                    return;
                }
                if (reply.ActivityLog is not { } page)
                {
                    ShowError(reply.Error ?? Loc.Text("Could not load activity."));
                    return;
                }
                retry = false;
                message.Text = Loc.Text("No activity recorded.");
                message.Visibility = page.Items.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
                more.Text = Loc.Text("Load more");
                more.Visibility = page.HasMore ? ViewStates.Visible : ViewStates.Gone;
                if (previous.SequenceEqual(page.Items)) return;
                previous = page.Items.ToArray();
                entries.RemoveAllViews();
                foreach (var item in previous) AddSpaced(entries, ActivityCard(item, client, token), 6);
            }
            catch (Exception ex) when (IsConnectionFailure(ex))
            {
                if (!token.IsCancellationRequested) ShowError(Loc.Text("Could not load activity."));
            }
            finally
            {
                loading = false;
                if (!token.IsCancellationRequested) more.Enabled = true;
            }
        }

        void ShowError(string text)
        {
            retry = true;
            message.Text = text;
            message.Visibility = ViewStates.Visible;
            more.Text = Loc.Text("Try again");
            more.Visibility = supported ? ViewStates.Visible : ViewStates.Gone;
        }
    }

    private View ActivityCard(ActivityLogItem item, ICompanionClient client, CancellationToken token, bool bookingHistory = false)
    {
        var status = Label(ActivityLogLabels.Status(item.Status), 13, PersonaColour(ActivityLogLabels.Colour(item.Status)), bold: true);
        var meta = bookingHistory ? item.ChatTitle : string.Join(" · ", new[] { item.Persona, item.ChatTitle, item.Scheduled ? Loc.Text("Scheduled task") : null,
            (item.FinishedAt ?? item.StartedAt).ToLocalTime().ToString("g", Loc.Culture) }.Where(part => !string.IsNullOrWhiteSpace(part)));
        var heading = bookingHistory ? item.StartedAt.ToString("g", Loc.Culture) : item.Title;
        var card = Card(status, Label(heading, 16, bold: true));
        if (!string.IsNullOrWhiteSpace(meta)) AddSpaced(card, Label(meta, 13, Muted), 4);
        if (!string.IsNullOrWhiteSpace(item.Detail)) AddSpaced(card, Label(item.Detail, 14, selectable: true), 4);
        if (item.Chat is not { } key) return card;
        var open = ActionButton(Loc.Text("Open chat"));
        AddSpaced(card, open, 4);
        open.Click += async (_, _) =>
        {
            open.Enabled = false;
            try
            {
                var reply = await client.RequestAsync(new("chat-details", Chat: key), token);
                if (token.IsCancellationRequested || client != _client) return;
                var chat = reply.Chats?.FirstOrDefault(candidate => candidate.Key == key);
                if (chat != null) OpenChat(chat);
                else Toast.MakeText(this, reply.Error ?? Loc.Text("This chat is no longer available."), ToastLength.Short)?.Show();
            }
            catch (Exception ex) when (IsConnectionFailure(ex))
            {
                if (!token.IsCancellationRequested) Toast.MakeText(this, Loc.Text("Could not load activity."), ToastLength.Short)?.Show();
            }
            finally { if (!token.IsCancellationRequested) open.Enabled = true; }
        };
        return card;
    }
}
