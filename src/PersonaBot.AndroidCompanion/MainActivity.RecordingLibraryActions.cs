using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private void ShowRecordingFilters(CompanionRecordingQuery initial, Action<CompanionRecordingQuery> apply, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        var fields = Column();
        fields.SetPadding(Dp(16), 0, Dp(16), Dp(8));
        var categories = Enum.GetValues<RecordingCategory>();
        var category = Picker(Loc.Text("Category"), [Loc.Text("All categories"), .. categories.Select(RecordingDetailsLabels.Category)],
            initial.Category is { } selectedCategory ? Array.IndexOf(categories, selectedCategory) + 1 : 0);
        var priority = Picker(Loc.Text("Priority"), [Loc.Text("Any priority"), .. Enumerable.Range(0, 11).Select(value => $"{value}/10")],
            (initial.Priority ?? -1) + 1);
        var state = Picker(Loc.Text("Issue status"), [Loc.Text("Any issue status"),
            .. Enum.GetValues<RecordingIssueStatus>().Select(value => RecordingDetailsLabels.Status(value)), Loc.Text("No issue status")], (int)initial.Status);
        var kind = Picker(Loc.Text("Media type"), [Loc.Text("All media"), Loc.Text("Screenshots"), Loc.Text("Videos")],
            initial.Kind is { } media ? (int)media + 1 : 0);
        var sort = Picker(Loc.Text("Sort"), [Loc.Text("Newest first"), Loc.Text("Oldest first"), Loc.Text("Highest priority"),
            Loc.Text("Lowest priority"), Loc.Text("Category")], (int)initial.Sort);
        var scroll = new ScrollView(this);
        scroll.AddView(fields);
        using var builder = Dialog();
        builder.SetTitle(Loc.Text("Filters"));
        builder.SetView(scroll);
        builder.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
        builder.SetPositiveButton(Loc.Text("Done"), (_, _) => apply(initial with
        {
            Category = category.SelectedItemPosition > 0 ? categories[category.SelectedItemPosition - 1] : null,
            Priority = priority.SelectedItemPosition > 0 ? priority.SelectedItemPosition - 1 : null,
            Status = (RecordingIssueFilter)Math.Max(0, state.SelectedItemPosition),
            Kind = kind.SelectedItemPosition > 0 ? (RecordingKind)(kind.SelectedItemPosition - 1) : null,
            Sort = (RecordingSort)Math.Max(0, sort.SelectedItemPosition)
        }));
        var dialog = builder.Create()!;
        var close = token.Register(() => RunOnUiThread(dialog.Dismiss));
        dialog.DismissEvent += (_, _) => close.Dispose();
        dialog.Show();

        Spinner Picker(string label, string[] choices, int selected)
        {
            AddSpaced(fields, Label(label, 14, Muted));
            var picker = new Spinner(this) { ContentDescription = label };
            var adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerDropDownItem, choices);
            picker.Adapter = adapter;
            picker.SetSelection(selected);
            AddSpaced(fields, picker, 2);
            return picker;
        }
    }

    private void BindRecordingActions(ICompanionClient client, CompanionChatKey chat, CompanionRecording item, Button actions,
        bool remoteActions, Func<byte[]?> frame, Action dismiss, Action refresh, CancellationToken token)
    {
        var sending = false;
        actions.Click += (_, _) =>
        {
            var menu = new PopupMenu(this, actions);
            var items = menu.Menu!;
            items.Add(0, 1, 0, Loc.Text("Attach to message"))!.SetEnabled(frame() != null);
            if (remoteActions)
            {
                items.Add(0, 2, 1, Loc.Text("Open folder"));
                items.Add(0, 3, 2, Loc.Text("Delete…"))!.SetEnabled(!item.IsLive);
            }
            menu.MenuItemClick += (_, selected) =>
            {
                if (token.IsCancellationRequested || sending) return;
                switch (selected.Item?.ItemId)
                {
                    case 1 when frame() is { Length: > 0 and <= CompanionUpload.MaximumBytes } jpeg:
                        _attachments[chat] = new("recording-frame.jpg", jpeg);
                        Show(Tab.Chats);
                        Toast.MakeText(this, Loc.Text("Attached the screenshot to your next message."), ToastLength.Short)?.Show();
                        break;
                    case 2: _ = RunAsync("recording-folder"); break;
                    case 3:
                        using (var confirm = Dialog())
                        {
                            confirm.SetTitle(Loc.Text("Delete?"));
                            confirm.SetMessage(item.IsVideo
                                ? Loc.Format("Delete this recording (\"{0}\")? It can't be undone.", item.Reason)
                                : Loc.Format("Delete this screenshot (\"{0}\")? It can't be undone.", item.Reason));
                            confirm.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
                            confirm.SetPositiveButton(Loc.Text("Delete"), (_, _) => _ = RunAsync("recording-delete"));
                            confirm.Show();
                        }
                        break;
                }
            };
            menu.Show();
        };

        async Task RunAsync(string action)
        {
            if (token.IsCancellationRequested || sending) return;
            sending = true;
            actions.Enabled = false;
            try
            {
                var result = await client.RequestAsync(new(action, chat, RecordingId: item.Id), token);
                if (token.IsCancellationRequested) return;
                if (result.Error is { } error) Toast.MakeText(this, error, ToastLength.Long)?.Show();
                else if (action == "recording-delete") { refresh(); dismiss(); }
            }
            catch (Exception error) when (IsConnectionFailure(error))
            {
                if (!token.IsCancellationRequested) Toast.MakeText(this, Loc.Text("Could not load this recording."), ToastLength.Long)?.Show();
            }
            finally { sending = false; if (!token.IsCancellationRequested) actions.Enabled = true; }
        }
    }

    private void BindRecordingReview(ICompanionClient client, CompanionChatKey chat, Button button, TextView status,
        CancellationToken token, Action refresh)
    {
        var active = false;
        button.Click += (_, _) =>
        {
            if (token.IsCancellationRequested) return;
            if (active) { _ = RequestAsync("recording-review-cancel"); return; }
            using var confirm = Dialog();
            confirm.SetTitle(Loc.Text("Classify uncategorized screenshots"));
            confirm.SetMessage(Loc.Text("Send uncategorized screenshots and their capture details from this chat to the configured AI model."));
            confirm.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
            confirm.SetPositiveButton(Loc.Text("Classify uncategorized screenshots"), (_, _) => _ = ReviewAsync());
            confirm.Show();
        };

        async Task<CompanionRecordingReview?> RequestAsync(string action)
        {
            try
            {
                var reply = await client.RequestAsync(new(action, chat), token);
                if (!token.IsCancellationRequested && reply.Error is { } error) Show(error);
                return reply.RecordingReview;
            }
            catch (Exception error) when (IsConnectionFailure(error))
            {
                if (!token.IsCancellationRequested) Show(Loc.Text("Could not load recordings. Check your connection to the PC."));
                return null;
            }
        }

        async Task ReviewAsync()
        {
            if (token.IsCancellationRequested || active) return;
            active = true;
            button.Text = Loc.Text("Cancel review");
            button.ContentDescription = button.Text;
            Show(Loc.Text("Finding uncategorized screenshots in this chat…"));
            try
            {
                var state = await RequestAsync("recording-review-start");
                while (state is { Running: true } && !token.IsCancellationRequested)
                {
                    if (state.Total > 0) Show(Loc.Format("Reviewed {0}/{1} · {2} classified", state.Reviewed, state.Total, state.Classified));
                    await Task.Delay(1200, token);
                    state = await RequestAsync("recording-review-status");
                }
                if (state == null || token.IsCancellationRequested) return;
                Show(state.Error ?? (state.Cancelled ? Loc.Text("Review cancelled. Saved classifications have been kept.") :
                    state.Total == 0 ? Loc.Text("There are no uncategorized screenshots in this chat.") :
                    Loc.Format("Classified {0} of {1} screenshots. {2} skipped.", state.Classified, state.Total, state.Skipped)));
                refresh();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                active = false;
                if (!token.IsCancellationRequested)
                {
                    button.Text = Loc.Text("Classify");
                    button.ContentDescription = Loc.Text("Classify uncategorized screenshots");
                }
            }
        }

        void Show(string message)
        {
            status.Text = message;
            status.Visibility = ViewStates.Visible;
        }
    }
}
