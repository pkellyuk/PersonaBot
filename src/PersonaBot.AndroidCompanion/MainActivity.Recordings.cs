using System.Diagnostics;
using Android.App;
using Android.Graphics;
using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private void ShowRecordings(ICompanionClient client, CompanionChat chat, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        var panel = Column();
        var dialog = RecordingDialog(panel);
        AddRecordingHeader(panel, dialog, Loc.Text("Recordings"));
        panel.AddView(Label(chat.Title, 14, Muted));
        var search = Field(Loc.Text("Search notes and visual tags…"), "");
        search.SetSingleLine(true);
        search.SetFilters([new global::Android.Text.InputFilterLengthFilter(500)]);
        search.Visibility = ViewStates.Gone;
        AddSpaced(panel, search, 4);
        var libraryActions = new LinearLayout(this) { Visibility = ViewStates.Gone, BaselineAligned = false };
        var filters = ActionButton(Loc.Text("Filters"));
        libraryActions.AddView(filters, new LinearLayout.LayoutParams(0, -1, 1));
        var classify = ActionButton(Loc.Text("Classify"));
        classify.ContentDescription = Loc.Text("Classify uncategorized screenshots");
        libraryActions.AddView(classify, new LinearLayout.LayoutParams(0, -1, 1) { LeftMargin = Dp(6) });
        AddSpaced(panel, libraryActions, 4);
        var reviewStatus = Label("", 13, Muted);
        reviewStatus.Visibility = ViewStates.Gone;
        panel.AddView(reviewStatus);
        var status = Label("", 13, Muted);
        panel.AddView(status);
        var rows = Column();
        var scroll = new ScrollView(this) { FillViewport = true };
        scroll.AddView(rows);
        panel.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        var more = ActionButton(Loc.Text("Load more"));
        AddSpaced(panel, more);

        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stop = lifetime.Token;
        var closed = token.Register(() => RunOnUiThread(dialog.Dismiss));
        var thumbnails = new List<Bitmap>();
        dialog.DismissEvent += (_, _) =>
        {
            lifetime.Cancel();
            ClearRows();
            closed.Dispose();
            lifetime.Dispose();
            dialog.Dispose();
        };
        var query = new CompanionRecordingQuery();
        var supportsLibrary = true;
        CancellationTokenSource? pending = null;
        CompanionRecording? before = null;
        more.Click += (_, _) => _ = LoadAsync();
        search.TextChanged += (_, _) =>
        {
            query = query with { Search = search.Text ?? "" };
            Refresh();
        };
        filters.Click += (_, _) => ShowRecordingFilters(query, selected => { query = selected; Refresh(); }, stop);
        BindRecordingReview(client, chat.Key, classify, reviewStatus, stop, Refresh);
        ShowRecordingDialog(dialog);
        _ = LoadAsync();

        void Refresh()
        {
            if (stop.IsCancellationRequested) return;
            pending?.Cancel();
            before = null;
            ClearRows();
            _ = LoadAsync(delay: true);
        }

        void ClearRows()
        {
            rows.RemoveAllViews();
            foreach (var thumbnail in thumbnails) thumbnail.Dispose();
            thumbnails.Clear();
        }

        async Task LoadAsync(bool delay = false)
        {
            if (stop.IsCancellationRequested) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(stop);
            pending = request;
            more.Enabled = false;
            status.Visibility = ViewStates.Visible;
            status.Text = Loc.Text("Loading recordings…");
            try
            {
                if (delay) await Task.Delay(180, request.Token);
                CompanionReply reply = new();
                if (supportsLibrary)
                {
                    reply = await client.RequestAsync(new("recording-search", chat.Key, RecordingId: before?.Id,
                        RecordingQuery: query), request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    if (reply.RecordingCount.HasValue)
                    {
                        search.Visibility = libraryActions.Visibility = ViewStates.Visible;
                    }
                    else if (before == null && query == new CompanionRecordingQuery()) supportsLibrary = false;
                }
                if (!supportsLibrary)
                {
                    reply = await client.RequestAsync(new("recording-list", chat.Key, RecordingId: before?.Id,
                        RecordingStartedAt: before?.StartedAt), request.Token);
                }
                request.Token.ThrowIfCancellationRequested();
                if (reply.Recordings == null)
                {
                    status.Text = reply.Error == Loc.Text("Invalid companion request.")
                        ? Loc.Text("Update PersonaBot on your PC to view recordings here.")
                        : reply.Error ?? Loc.Text("Update PersonaBot on your PC to view recordings here.");
                    more.Visibility = ViewStates.Gone;
                    return;
                }
                foreach (var item in reply.Recordings)
                {
                    var text = Column();
                    text.AddView(Label(RecordingKindLabel(item), 13, Accent, bold: true));
                    text.AddView(Label(item.Reason, 16, bold: true));
                    if (supportsLibrary)
                    {
                        text.AddView(Label($"{RecordingDetailsLabels.Category(item.Category)} · {item.Priority}/10", 13, Muted));
                        if (item.IssueStatus is { } issue) text.AddView(Label(RecordingDetailsLabels.Status(issue), 13, Muted));
                    }
                    text.AddView(Label(RecordingCaption(item), 13, Muted));
                    var row = new LinearLayout(this);
                    if (item.Thumbnail is { } bytes && BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length) is { } picture)
                    {
                        thumbnails.Add(picture);
                        var preview = new ImageView(this);
                        preview.SetScaleType(ImageView.ScaleType.FitCenter);
                        preview.SetImageBitmap(picture);
                        row.AddView(preview, new LinearLayout.LayoutParams(Dp(72), Dp(54)) { RightMargin = Dp(8) });
                    }
                    row.AddView(text, new LinearLayout.LayoutParams(0, -2, 1));
                    var card = Card(row);
                    card.Clickable = card.Focusable = true;
                    card.Click += (_, _) => { HideKeyboard(search); _ = ShowRecordingAsync(client, chat.Key, item, supportsLibrary, Refresh, stop); };
                    AddSpaced(rows, card);
                }
                before = reply.Recordings.LastOrDefault() ?? before;
                status.Text = reply.RecordingCount is { } count
                    ? count == 0 ? Loc.Text("No recordings match.") : Loc.Plural(count, "{0} recording", "{0} recordings")
                    : before == null ? Loc.Text("No recordings in this chat.") : "";
                status.Visibility = string.IsNullOrEmpty(status.Text) ? ViewStates.Gone : ViewStates.Visible;
                more.Visibility = reply.HasMoreRecordings && reply.Recordings.Count > 0 ? ViewStates.Visible : ViewStates.Gone;
                more.Text = Loc.Text("Load more");
            }
            catch (Exception error) when (IsConnectionFailure(error))
            {
                if (request.IsCancellationRequested) return;
                status.Visibility = ViewStates.Visible;
                status.Text = ConnectionProblem(error, Loc.Text("Could not load recordings. Check your connection to the PC."));
                more.Text = Loc.Text("Retry");
            }
            finally
            {
                if (ReferenceEquals(pending, request))
                {
                    pending = null;
                    if (!stop.IsCancellationRequested) more.Enabled = true;
                }
            }
        }
    }

    private async Task ShowRecordingAsync(ICompanionClient client, CompanionChatKey chat, CompanionRecording item,
        bool supportsLibrary, Action refresh, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stop = lifetime.Token;
        using var panel = Column();
        using var dialog = RecordingDialog(panel);
        var header = AddRecordingHeader(panel, dialog, RecordingKindLabel(item));
        var actions = ActionButton("⋯");
        actions.ContentDescription = Loc.Text("Recording actions");
        header.AddView(actions, new LinearLayout.LayoutParams(Dp(44), Dp(44)));
        panel.AddView(Label(RecordingCaption(item), 13, Muted));
        using var image = new RecordingImageView(this) { ContentDescription = RecordingKindLabel(item) };
        image.SetBackgroundColor(Color.Black);
        panel.AddView(image, new LinearLayout.LayoutParams(-1, 0, 1) { TopMargin = Dp(8) });
        var status = Label(Loc.Text("Loading recording…"), 13, Muted);
        panel.AddView(status);
        var controls = new LinearLayout(this);
        controls.SetGravity(GravityFlags.CenterVertical);
        var play = ActionButton(Loc.Text("Play"), primary: true);
        var scrub = new SeekBar(this) { ContentDescription = Loc.Text("Recording position"), Enabled = false };
        var clock = Label("", 12, Muted);
        controls.AddView(play, new LinearLayout.LayoutParams(-2, Dp(44)));
        controls.AddView(scrub, new LinearLayout.LayoutParams(0, Dp(44), 1));
        controls.AddView(clock);
        panel.AddView(controls);
        controls.Visibility = ViewStates.Gone;

        var edit = ActionButton(Loc.Text("Recording details"));
        edit.Visibility = ViewStates.Gone;
        AddSpaced(panel, edit, 4);
        CompanionRecordingDetails? currentDetails = null;
        void UpdateDetails(CompanionRecordingDetails details)
        {
            currentDetails = details;
            edit.Text = $"{Loc.Text("Recording details")} · {RecordingDetailsLabels.Status(details.Status)}";
            edit.Visibility = ViewStates.Visible;
        }

        var details = Column();
        details.AddView(Label(item.Reason, 15, bold: true, selectable: true));
        if (item.Summary is { Length: > 0 } summary) details.AddView(Label(summary, 14, Muted, selectable: true));
        if (item.IsLive) details.AddView(Label(Loc.Text("Still recording: reopen it after it stops to see all of it."), 13, Amber));
        var seen = Label("", 13, Amber);
        seen.Visibility = ViewStates.Gone;
        details.AddView(seen);
        var detailsScroll = new ScrollView(this);
        detailsScroll.AddView(details);
        var detailsHeight = Math.Clamp((Resources?.Configuration?.ScreenHeightDp ?? 600) / 6, 44, 100);
        panel.AddView(detailsScroll, new LinearLayout.LayoutParams(-1, Dp(detailsHeight)) { TopMargin = Dp(4) });

        Bitmap? bitmap = null;
        byte[]? shownFrame = null;
        IReadOnlyList<string?>? labels = null;
        int position = 0, batchStart = -1;
        IReadOnlyList<byte[]?> batch = [];
        IReadOnlyList<long> times = [];
        CancellationTokenSource? movement = null;
        edit.Click += (_, _) =>
        {
            if (currentDetails is not { } details || stop.IsCancellationRequested) return;
            movement?.Cancel();
            EditRecordingDetails(client, chat, item.Id, details, saved => { UpdateDetails(saved); refresh(); }, stop);
        };
        BindRecordingActions(client, chat, item, actions, supportsLibrary, () => shownFrame, dialog.Dismiss, refresh, stop);
        var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDismiss(object? sender, EventArgs args)
        {
            if (!stop.IsCancellationRequested) lifetime.Cancel();
            dismissed.TrySetResult();
        }
        dialog.DismissEvent += OnDismiss;
        using var closed = token.Register(() => RunOnUiThread(dialog.Dismiss));
        ShowRecordingDialog(dialog);
        play.Click += (_, _) =>
        {
            if (movement != null && play.Text == Loc.Text("Pause"))
            {
                movement.Cancel();
                play.Text = Loc.Text("Play");
            }
            else _ = MoveAsync(position == times.Count - 1 ? 0 : position, playing: true);
        };
        scrub.ProgressChanged += (_, args) =>
        {
            if (args.FromUser) _ = MoveAsync(args.Progress, playing: false, delaySeek: true);
        };
        try
        {
            try
            {
                var reply = await client.RequestAsync(new("recording-timeline", chat, RecordingId: item.Id, ImagePosition: item.MatchFrame), stop);
                if (stop.IsCancellationRequested) return;
                if (reply.RecordingDetails is { } loadedDetails) UpdateDetails(loadedDetails);
                times = reply.RecordingTimesMs ?? [];
                labels = reply.RecordingFrameLabels;
                if (times.Count == 0) status.Text = reply.Error ?? Loc.Text("No frames were recorded.");
                else
                {
                    scrub.Max = times.Count - 1;
                    scrub.Enabled = times.Count > 1;
                    controls.Visibility = times.Count > 1 ? ViewStates.Visible : ViewStates.Gone;
                    await MoveAsync(Math.Clamp(reply.RecordingStartPosition ?? 0, 0, times.Count - 1), playing: false);
                }
            }
            catch (Exception error) when (IsConnectionFailure(error))
            {
                if (!stop.IsCancellationRequested)
                    status.Text = ConnectionProblem(error, Loc.Text("Could not load this recording."));
            }
            await dismissed.Task.WaitAsync(stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            dialog.DismissEvent -= OnDismiss;
            dialog.Dismiss();
            image.SetImageDrawable(null);
            bitmap?.Dispose();
        }

        async Task MoveAsync(int start, bool playing, bool delaySeek = false)
        {
            if (stop.IsCancellationRequested || start < 0 || start >= times.Count) return;
            movement?.Cancel();
            using var move = CancellationTokenSource.CreateLinkedTokenSource(stop);
            movement = move;
            var moveToken = move.Token;
            play.Text = playing ? Loc.Text("Pause") : Loc.Text("Play");
            try
            {
                if (delaySeek) await Task.Delay(120, moveToken);
                var playback = Stopwatch.StartNew();
                for (var index = start; index < times.Count; index++)
                {
                    moveToken.ThrowIfCancellationRequested();
                    if (index < batchStart || index - batchStart >= batch.Count)
                    {
                        var reply = await client.RequestAsync(new("recording-frames", chat,
                            RecordingId: item.Id, RecordingOffset: index), moveToken);
                        moveToken.ThrowIfCancellationRequested();
                        batch = reply.RecordingFrames ?? [];
                        batchStart = index;
                        if (batch.Count == 0) throw new CompanionConnectionException(reply.Error ?? Loc.Text("Could not load this frame."));
                    }
                    var wait = times[index] - times[start] - playback.ElapsedMilliseconds;
                    if (playing && wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), moveToken);

                    var jpeg = batch[index - batchStart];
                    var next = jpeg == null ? null : await Task.Run(() => BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length), moveToken);
                    if (moveToken.IsCancellationRequested) { next?.Dispose(); return; }
                    image.ShowFrame(next);
                    bitmap?.Dispose();
                    bitmap = next;
                    shownFrame = next != null ? jpeg : null;
                    position = index;
                    scrub.Progress = index;
                    clock.Text = $"{RecordingClock(times[index])} / {RecordingClock(times[^1])}";
                    status.Text = next == null ? Loc.Text("This frame is unavailable.") : "";
                    status.Visibility = next == null ? ViewStates.Visible : ViewStates.Gone;
                    seen.Text = labels?.ElementAtOrDefault(index);
                    seen.Visibility = string.IsNullOrEmpty(seen.Text) ? ViewStates.Gone : ViewStates.Visible;
                    if (!playing) break;
                    if (index == start) playback.Restart();
                }
            }
            catch (Exception error) when (IsConnectionFailure(error) || error is Java.Lang.IllegalArgumentException)
            {
                if (!moveToken.IsCancellationRequested)
                {
                    status.Text = ConnectionProblem(error, Loc.Text("Could not load this frame."));
                    status.Visibility = ViewStates.Visible;
                }
            }
            finally
            {
                if (ReferenceEquals(movement, move))
                {
                    movement = null;
                    if (!stop.IsCancellationRequested) play.Text = Loc.Text("Play");
                }
            }
        }
    }

    private Dialog RecordingDialog(LinearLayout panel)
    {
        var dialog = new Dialog(this);
        dialog.RequestWindowFeature((int)WindowFeatures.NoTitle);
        dialog.Window?.SetBackgroundDrawable(new global::Android.Graphics.Drawables.ColorDrawable(Canvas));
        panel.SetBackgroundColor(Canvas);
        panel.SetPadding(Dp(12), Dp(8), Dp(12), Dp(12));
        dialog.SetContentView(panel);
        return dialog;
    }

    private static void ShowRecordingDialog(Dialog dialog)
    {
        dialog.Show();
        dialog.Window?.SetLayout(-1, -1);
    }

    private LinearLayout AddRecordingHeader(LinearLayout panel, Dialog dialog, string title)
    {
        var header = new LinearLayout(this);
        header.SetGravity(GravityFlags.CenterVertical);
        var back = ActionButton("‹");
        back.ContentDescription = Loc.Text("Back");
        back.Click += (_, _) => dialog.Dismiss();
        header.AddView(back, new LinearLayout.LayoutParams(Dp(44), Dp(44)) { RightMargin = Dp(10) });
        header.AddView(Label(title, 20, bold: true), new LinearLayout.LayoutParams(0, -2, 1));
        panel.AddView(header);
        return header;
    }

    private static string RecordingKindLabel(CompanionRecording item) =>
        item.IsLive ? Loc.Text("Recording in progress") : item.IsVideo ? Loc.Text("Recording") : Loc.Text("Screenshot");

    private static string RecordingCaption(CompanionRecording item)
    {
        var text = $"{item.MadeBy} · {item.StartedAt.ToLocalTime():g}";
        return item.IsVideo && item.EndedAt is { } end ? $"{text} · {RecordingClock((long)(end - item.StartedAt).TotalMilliseconds)}" : text;
    }

    private static string RecordingClock(long milliseconds) =>
        TimeSpan.FromMilliseconds(Math.Max(0, milliseconds)).ToString(@"m\:ss");
}
