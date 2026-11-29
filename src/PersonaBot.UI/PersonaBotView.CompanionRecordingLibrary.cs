using SkiaSharp;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private readonly Dictionary<string, (CancellationTokenSource Stop, CompanionRecordingReview State)> _companionReviews = [];

    public Task<CompanionReply> SearchCompanionRecordingsAsync(CompanionChatKey key, CompanionRecordingQuery query,
        string? after, CancellationToken token)
    {
        ExistingCompanionProject(key);
        if (query.Search is not { Length: <= 500 } || query.Priority is < 0 or > 10 ||
            !Enum.IsDefined(query.Status) || !Enum.IsDefined(query.Sort) ||
            query.Category is { } category && !Enum.IsDefined(category) || query.Kind is { } kind && !Enum.IsDefined(kind) ||
            after is { Length: > 128 })
            return Task.FromResult(new CompanionReply(Error: Loc.Text("Invalid companion request.")));

        var store = _recordings;
        return Task.Run(() =>
        {
            const int pageSize = 30;
            try
            {
                var matches = RecordingBrowse.Find(store?.List(null, int.MaxValue, chatId: key.ChatId) ?? [], query.Search,
                    query.Category, query.Priority, query.Kind, query.Status, query.Sort, token);
                var start = 0;
                if (after != null)
                {
                    while (start < matches.Count && matches[start].Recording.Id != after) start++;
                    if (start == matches.Count) return new CompanionReply(Recordings: [], RecordingCount: matches.Count);
                    start++;
                }
                var page = matches.Skip(start).Take(pageSize).Select(match =>
                {
                    token.ThrowIfCancellationRequested();
                    var row = match.Recording;
                    return new CompanionRecording(row.Id, row.Kind == RecordingKind.Video, row.IsLive, row.StartedAt,
                        row.EndedAt, row.MadeBy, row.Reason, row.Summary, row.Classification.Category,
                        row.Classification.Priority, row.IssueStatus, match.Frame, CompanionRecordingThumbnail(row));
                }).ToArray();
                return new CompanionReply(Recordings: page, HasMoreRecordings: start + page.Length < matches.Count,
                    RecordingCount: matches.Count);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                return new CompanionReply(Error: Loc.Text("Could not load recordings. Check your connection to the PC."));
            }
        }, token);
    }

    private static byte[]? CompanionRecordingThumbnail(Recording recording)
    {
        try
        {
            using var original = SKBitmap.Decode(recording.FramePath(1));
            if (original == null) return null;
            var scale = Math.Min(1, 192d / Math.Max(original.Width, original.Height));
            using var thumbnail = original.Resize(new SKImageInfo(Math.Max(1, (int)(original.Width * scale)),
                Math.Max(1, (int)(original.Height * scale))), SKSamplingOptions.Default);
            using var data = thumbnail?.Encode(SKEncodedImageFormat.Jpeg, 70);
            return data?.ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public async Task<CompanionReply> ManageCompanionRecordingAsync(CompanionChatKey key, string id, bool delete, CancellationToken token)
    {
        ExistingCompanionProject(key);
        if (_recordings is not { } store || store.Get(id) is not { } recording || recording.ChatId != key.ChatId)
            return new(Error: Loc.Text("This recording has been removed."));
        if (delete && recording.IsLive) return new(Error: Loc.Text("Stop the recording before deleting it."));
        try
        {
            if (!delete)
            {
                if (!Directory.Exists(recording.Folder) || !await OpenRecordingFolderAsync(recording))
                    return new(Error: Loc.Text("This recording has been removed."));
            }
            else
            {
                await Task.Run(() => store.Delete(id), token);
                if (_chatStore?.ActiveId == key.ChatId) { RefreshTimeline(); _refreshRecordingLibrary?.Invoke(); }
            }
            return new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        {
            return new(Error: delete ? Loc.Format("Couldn't delete it: {0}", error.Message)
                : Loc.Format("Could not open the recording. {0}", error.Message));
        }
    }

    public CompanionReply CompanionReview(CompanionChatKey key, string action)
    {
        ExistingCompanionProject(key);
        var chatId = key.ChatId;
        if (_companionReviews.TryGetValue(chatId, out var current))
        {
            if (action == "recording-review-cancel" && current.State.Running) current.Stop.Cancel();
            if (action != "recording-review-start" || current.State.Running)
            {
                if (!current.State.Running) _companionReviews.Remove(chatId);
                return new(RecordingReview: current.State);
            }
        }
        if (action != "recording-review-start" || _recordings is not { } store) return new();
        var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var initial = new CompanionRecordingReview(true, 0, 0, 0, 0);
        _companionReviews[chatId] = (stop, initial);
        _ = RunAsync(store, stop);
        return new(RecordingReview: initial);

        async Task RunAsync(RecordingStore recordings, CancellationTokenSource reviewStop)
        {
            var state = initial;
            var progress = new Progress<RecordingReviewProgress>(item =>
            {
                if (!state.Running) return;
                state = new(true, item.Reviewed, item.Total, item.Classified, item.Skipped);
                _companionReviews[chatId] = (reviewStop, state);
            });
            try
            {
                var result = await Task.Run(() => RecordingReview.ReviewAsync(recordings, chatId, _settings, progress, reviewStop.Token), reviewStop.Token);
                state = new(false, result.Reviewed, result.Total, result.Classified, result.Skipped);
            }
            catch (OperationCanceledException) when (reviewStop.IsCancellationRequested)
            {
                state = state with { Running = false, Cancelled = true };
            }
            catch (Exception error)
            {
                state = state with { Running = false, Error = Loc.Format("Review couldn’t finish. {0}", error.Message) };
            }
            _companionReviews[chatId] = (reviewStop, state);
            reviewStop.Dispose();
            if (_chatStore?.ActiveId == chatId) { RefreshTimeline(); _refreshRecordingLibrary?.Invoke(); }
        }
    }
}
