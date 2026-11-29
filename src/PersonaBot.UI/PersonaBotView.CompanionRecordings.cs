namespace PersonaBot;

public sealed partial class PersonaBotView
{
    public Task<CompanionReply> CompanionRecordingsAsync(CompanionChatKey key, DateTimeOffset? startedAt, string? id, CancellationToken token)
    {
        ExistingCompanionProject(key);
        const int pageSize = 30;
        if (startedAt.HasValue != (id != null) || id is { Length: 0 or > 128 })
            return Task.FromResult(new CompanionReply(Error: Loc.Text("Invalid companion request.")));
        (DateTimeOffset, string)? before = startedAt is { } start && id != null ? (start, id) : null;
        var store = _recordings;
        return Task.Run(() =>
        {
            var rows = store?.List(null, limit: pageSize + 1, chatId: key.ChatId, before: before).Reverse().ToArray() ?? [];
            var items = rows.Take(pageSize).Select(row => new CompanionRecording(row.Id,
                row.Kind == RecordingKind.Video, row.IsLive, row.StartedAt, row.EndedAt, row.MadeBy, row.Reason, row.Summary)).ToArray();
            return new CompanionReply(Recordings: items, HasMoreRecordings: rows.Length > pageSize);
        }, token);
    }

    public Task<CompanionReply> CompanionRecordingAsync(CompanionChatKey key, string id, int? offset, CancellationToken token,
        int? matchFrame = null)
    {
        ExistingCompanionProject(key);
        var store = _recordings;
        return Task.Run(async () =>
        {
            var recording = store?.Get(id);
            if (recording == null || recording.ChatId != key.ChatId)
                return new CompanionReply(Error: Loc.Text("This recording has been removed."));

            IReadOnlyList<(int Index, TimeSpan Offset)> frames;
            try { frames = recording.Frames(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new CompanionReply(Error: Loc.Text("Could not load this recording."));
            }
            if (offset is not { } first)
            {
                var startPosition = matchFrame is > 0 ? frames.ToList().FindIndex(frame => frame.Index == matchFrame) : 0;
                IReadOnlyList<string?>? labels = null;
                try
                {
                    var tagged = RecordingTags.Read(recording).GroupBy(item => item.Frame).ToDictionary(group => group.Key, group => group.Last());
                    if (tagged.Count != 0) labels = frames.Select(frame => RecordingFrameLabel(tagged.GetValueOrDefault(frame.Index))).ToArray();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                return new CompanionReply(RecordingTimesMs: frames.Select(frame => (long)frame.Offset.TotalMilliseconds).ToArray(),
                    RecordingDetails: ReadRecordingDetails(recording), RecordingStartPosition: Math.Max(0, startPosition), RecordingFrameLabels: labels);
            }
            if (first < 0 || first >= frames.Count)
                return new CompanionReply(Error: Loc.Text("This frame is unavailable."));

            // Leave room for base64 expansion in the existing 4 MiB reply. Read only the requested batch.
            const int batchBytes = 3_000_000;
            var remaining = batchBytes;
            var batch = new List<byte[]?>(6);
            foreach (var frame in frames.Skip(first).Take(6))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await using var file = new FileStream(recording.FramePath(frame.Index), FileMode.Open, FileAccess.Read,
                        FileShare.Read | FileShare.Delete, bufferSize: 4096, useAsync: true);
                    var size = file.Length;
                    if (size <= 0 || size > batchBytes) { batch.Add(null); continue; }
                    if (size > remaining) break;
                    var bytes = new byte[(int)size];
                    await file.ReadExactlyAsync(bytes, token);
                    batch.Add(bytes);
                    remaining -= bytes.Length;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { batch.Add(null); }
            }
            return new CompanionReply(RecordingFrames: batch);
        }, token);
    }

    public async Task<CompanionReply> SaveCompanionRecordingAsync(CompanionChatKey key, string id,
        CompanionRecordingEdit edit, CancellationToken token)
    {
        ExistingCompanionProject(key);
        if (_recordings is not { } store) return new(Error: Loc.Text("This recording has been removed."));
        try
        {
            var details = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                store.SaveDetailsForChat(key.ChatId, id, edit);
                return store.Get(id) is { } saved && saved.ChatId == key.ChatId ? ReadRecordingDetails(saved) : null;
            }, token);
            if (details == null) return new(Error: Loc.Text("This recording has been removed."));
            if (_chatStore?.ActiveId == key.ChatId) RefreshTimeline();
            return new(RecordingDetails: details);
        }
        catch (ArgumentException error) { return new(Error: error.Message); }
        catch (Microsoft.Data.Sqlite.SqliteException) { return new(Error: Loc.Text("Could not save recording details.")); }
    }

    private static CompanionRecordingDetails ReadRecordingDetails(Recording recording) =>
        new(recording.Classification.Category, recording.Classification.Priority, recording.IssueStatus, recording.IssueNotes);
}
