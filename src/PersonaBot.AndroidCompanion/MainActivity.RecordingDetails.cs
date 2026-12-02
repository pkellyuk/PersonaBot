using Android.Text;
using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private void EditRecordingDetails(ICompanionClient client, CompanionChatKey chat, string recordingId,
        CompanionRecordingDetails initial, Action<CompanionRecordingDetails> updated, CancellationToken token)
    {
        var panel = Column();
        var dialog = RecordingDialog(panel);
        AddRecordingHeader(panel, dialog, Loc.Text("Recording details"));
        var form = Column();
        var scroll = new ScrollView(this);
        scroll.AddView(form);
        panel.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        var status = Label("", 14, Muted);
        var save = ActionButton(Loc.Text("Save"), primary: true);
        panel.AddView(status);
        panel.AddView(save);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stop = lifetime.Token;

        var categories = Enum.GetValues<RecordingCategory>();
        RecordingIssueStatus?[] statuses = [null, .. Enum.GetValues<RecordingIssueStatus>().Select(value => (RecordingIssueStatus?)value)];
        var category = AddPicker(Loc.Text("Category"), categories.Select(RecordingDetailsLabels.Category).ToArray());
        var priority = AddPicker(Loc.Text("Priority"), Enumerable.Range(0, 11).Select(value => $"{value}/10").ToArray());
        var issueStatus = AddPicker(Loc.Text("Issue status"), statuses.Select(RecordingDetailsLabels.Status).ToArray());
        var notes = Field(Loc.Text("Issue notes"), initial.Notes);
        notes.InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine | InputTypes.TextFlagCapSentences;
        notes.SetMinLines(3);
        notes.SetMaxLines(8);
        AddSpaced(form, Label(Loc.Text("Issue notes"), 14, Muted));
        AddSpaced(form, notes, 4);
        form.FocusableInTouchMode = true;
        form.RequestFocus();

        var close = token.Register(() => RunOnUiThread(dialog.Dismiss));
        dialog.DismissEvent += (_, _) =>
        {
            lifetime.Cancel();
            close.Dispose();
            lifetime.Dispose();
            dialog.Dispose();
        };
        var baseline = initial;
        ApplyDetails(initial);
        save.Click += async (_, _) =>
        {
            if (stop.IsCancellationRequested) return;
            var chosenCategory = categories[category.Get()];
            var chosenPriority = priority.Get();
            var chosenStatus = statuses[issueStatus.Get()];
            var chosenNotes = notes.Text ?? "";
            var edit = new CompanionRecordingEdit(
                chosenCategory == baseline.Category ? null : chosenCategory,
                chosenPriority == baseline.Priority ? null : chosenPriority,
                chosenStatus != baseline.Status, chosenStatus,
                chosenNotes == baseline.Notes ? null : chosenNotes);
            HideKeyboard(notes);
            if (edit is { Category: null, Priority: null, ChangeStatus: false, Notes: null })
            {
                status.Text = Loc.Text("Saved");
                return;
            }
            save.Enabled = notes.Enabled = category.Button.Enabled = priority.Button.Enabled = issueStatus.Button.Enabled = false;
            status.Text = "";
            try
            {
                var reply = await client.RequestAsync(new("recording-edit", chat, RecordingId: recordingId, RecordingEdit: edit), stop);
                if (stop.IsCancellationRequested) return;
                if (reply.RecordingDetails is not { } result)
                {
                    status.Text = reply.Error ?? Loc.Text("Could not save recording details.");
                    return;
                }
                baseline = result;
                ApplyDetails(result);
                updated(result);
                status.Text = Loc.Text("Saved");
            }
            catch (Exception error) when (IsConnectionFailure(error))
            {
                if (!stop.IsCancellationRequested)
                    status.Text = ConnectionProblem(error, Loc.Text("Could not save recording details."));
            }
            finally
            {
                if (!stop.IsCancellationRequested)
                    save.Enabled = notes.Enabled = category.Button.Enabled = priority.Button.Enabled = issueStatus.Button.Enabled = true;
            }
        };
        ShowRecordingDialog(dialog);
        dialog.Window?.SetSoftInputMode(SoftInput.AdjustResize | SoftInput.StateHidden);

        void ApplyDetails(CompanionRecordingDetails details)
        {
            category.Set(Array.IndexOf(categories, details.Category));
            priority.Set(details.Priority);
            issueStatus.Set(Array.IndexOf(statuses, details.Status));
            notes.Text = details.Notes;
        }

        (Button Button, Func<int> Get, Action<int> Set) AddPicker(string label, string[] choices)
        {
            var button = ActionButton(choices[0]);
            AddSpaced(form, Label(label, 14, Muted));
            AddSpaced(form, button, 4);
            var selected = 0;
            void Select(int index)
            {
                selected = Math.Clamp(index, 0, choices.Length - 1);
                button.Text = choices[selected];
                button.ContentDescription = $"{label} · {choices[selected]}";
            }
            button.Click += (_, _) =>
            {
                using var chooser = Dialog();
                chooser.SetTitle(label);
                chooser.SetSingleChoiceItems(choices, selected, (sender, selection) =>
                {
                    Select(selection.Which);
                    (sender as global::Android.App.AlertDialog)?.Dismiss();
                });
                chooser.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
                var choicesDialog = chooser.Create()!;
                var hideChoices = stop.Register(() => RunOnUiThread(choicesDialog.Dismiss));
                choicesDialog.DismissEvent += (_, _) => hideChoices.Dispose();
                choicesDialog.Show();
            };
            return (button, () => selected, Select);
        }
    }
}
