using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// xidentify on the timeline: screenshots and recordings are tagged by the local vision model as they are saved
/// (RecordingTags), and the strip can be searched for what they show; each result opens at the frame it was seen.
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly SemaphoreSlim _recordingTagGate = new(1);
    private readonly TextBox _recordingQuery = UiKit.FieldLook(new TextBox { PlaceholderText = Loc.Text("Find in recordings…"), Width = 190, FontSize = 12, VerticalAlignment = VerticalAlignment.Top });
    private int _recordingSearchGeneration;

    private Control BuildRecordingSearch()
    {
        Trace.WriteLine($"PersonaBotView.BuildRecordingSearch: tagger available={_platform.ScreenTagger != null}");
        ToolTip.SetTip(_recordingQuery, Loc.Text("Search recording titles and notes. Visual tags are also searched when the local vision model is installed."));
        _recordingQuery.Margin = new Thickness(0, 0, 8, 0);
        _recordingQuery.TextChanged += (_, _) =>
        {
            var generation = ++_recordingSearchGeneration;
            // Search once typing pauses.
            DispatcherTimer.RunOnce(() => { if (generation == _recordingSearchGeneration) RefreshTimeline(); }, TimeSpan.FromMilliseconds(300));
        };
        return _recordingQuery;
    }

    /// <summary>
    /// A screenshot's or recording's right-click menu on the timeline: the recording viewer's actions (open it, open its
    /// folder, attach a frame, delete), with the frame shown on the thumbnail as the one attached.
    /// </summary>
    private ContextMenu RecordingMenu(Recording recording, string framePath, int frame = 0)
    {
        ArgumentNullException.ThrowIfNull(recording);
        ArgumentNullException.ThrowIfNull(framePath);
        MenuItem Item(string header, string icon, Action action, bool danger = false) => UiKit.MenuEntry(header, icon, action, danger);
        var kind = recording.Kind == RecordingKind.Screenshot ? "screenshot" : "recording";
        var items = new List<Control>
        {
            Item(recording.Kind == RecordingKind.Screenshot ? "Open" : "Play", recording.Kind == RecordingKind.Screenshot ? UiIcons.Camera : UiIcons.Play, () => ShowRecording(recording.Id, frame)),
            Item("Open folder", UiIcons.Folder, () => _ = OpenRecordingFolderAsync(recording))
        };
        if (File.Exists(framePath)) items.Add(Item("Attach to message", UiIcons.Attach, () => AttachRecordingFrame(framePath)));
        items.Add(new Separator());
        items.Add(Item($"Delete {kind}…", UiIcons.Delete, () => ConfirmDeleteRecording(recording), danger: true));
        return new ContextMenu { ItemsSource = items };
    }

    private async Task OpenRecordingFolderAsync(Recording recording)
    {
        ArgumentNullException.ThrowIfNull(recording);
        Trace.WriteLine($"PersonaBotView.OpenRecordingFolderAsync enter: {recording.Folder}");
        var launcher = TopLevel.GetTopLevel(this)?.Launcher;
        if (launcher == null) Trace.TraceWarning("PersonaBotView.OpenRecordingFolderAsync: no launcher, folder not opened");
        if (launcher != null) await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(recording.Folder));
        Trace.WriteLine($"PersonaBotView.OpenRecordingFolderAsync exit: launched={launcher != null}");
    }

    /// <summary>Puts a recorded frame on the next message, to show the bot or ask about it.</summary>
    private void AttachRecordingFrame(string framePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(framePath);
        Trace.WriteLine($"PersonaBotView.AttachRecordingFrame enter: {framePath}");
        try
        {
            StageImageAttachment(File.ReadAllBytes(framePath));
            SetStatus(Loc.Text("Attached the screenshot to your next message."));
            Trace.WriteLine("PersonaBotView.AttachRecordingFrame exit: frame staged");
        }
        catch (IOException ex)
        {
            Trace.TraceWarning($"PersonaBotView.AttachRecordingFrame: {framePath} - {ex.Message}");
            SetStatus("Couldn't attach it: " + ex.Message);
        }
    }

    /// <summary>A quiet icon-and-label button for an icon bar.</summary>
    private static Button ToolButton(string icon, string label, string tip, Action action, string? colour = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        var button = new Button();
        UiKit.Look(button, icon, label, iconOnly: false, colour, tip: tip);
        button.Click += (_, _) => action();
        return button;
    }

    /// <summary>Tags one saved screenshot or recording in the background, one recording at a time.</summary>
    private async Task TagRecordingAsync(Recording recording)
    {
        ArgumentNullException.ThrowIfNull(recording);
        if (_platform.ScreenTagger is not { } tagger)
        {
            Trace.WriteLine($"PersonaBotView.TagRecordingAsync: no vision model, {recording.Id} not tagged");
            return;
        }
        Trace.WriteLine($"PersonaBotView.TagRecordingAsync enter: {recording.Id} ({recording.Kind})");
        try
        {
            await _recordingTagGate.WaitAsync(_lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            Trace.WriteLine($"PersonaBotView.TagRecordingAsync exit: closing, {recording.Id} not tagged");
            return;
        }
        try
        {
            var count = await RecordingTags.TagAsync(recording, tagger, _lifetime.Token);
            Trace.WriteLine($"PersonaBotView.TagRecordingAsync: {recording.Id} tagged {count} frames");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ArgumentException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"PersonaBotView.TagRecordingAsync: {recording.Id}: {ex.Message}");
        }
        finally
        {
            _recordingTagGate.Release();
        }
    }

    /// <summary>At start: recordings saved before tagging existed, or left part-tagged when the app closed; newest first.</summary>
    private async Task TagUntaggedRecordingsAsync()
    {
        if (_platform.ScreenTagger == null || _recordings == null)
        {
            Trace.WriteLine($"PersonaBotView.TagUntaggedRecordingsAsync: skipped (tagger={_platform.ScreenTagger != null}, recordings={_recordings != null})");
            return;
        }
        var store = _recordings;
        var pending = await Task.Run(() => store.List(null, 500).Where(r => !r.IsLive && !RecordingTags.IsComplete(r)).OrderByDescending(r => r.StartedAt).ToList());
        Trace.WriteLine($"PersonaBotView.TagUntaggedRecordingsAsync: {pending.Count} to tag");
        foreach (var recording in pending)
        {
            if (_lifetime.IsCancellationRequested)
            {
                Trace.WriteLine("PersonaBotView.TagUntaggedRecordingsAsync exit: closing, stopped tagging");
                return;
            }
            await TagRecordingAsync(recording);
        }
        Trace.WriteLine($"PersonaBotView.TagUntaggedRecordingsAsync exit: {pending.Count} done");
    }

    /// <summary>The strip shows the search's results: the frame of each sighting, with its label and times.</summary>
    private async Task SearchRecordingsAsync()
    {
        if (_recordings == null)
        {
            Trace.WriteLine("PersonaBotView.SearchRecordingsAsync: no recording store, nothing to search");
            return;
        }
        var store = _recordings;
        var query = _recordingQuery.Text ?? "";
        var persona = _persona.Id;
        var project = _machineTabs ? _chatStore?.ProjectId : null;
        var generation = _recordingSearchGeneration;
        var matches = await Task.Run(() => RecordingTags.Search(store.List(persona, projectId: project), query));
        if (generation != _recordingSearchGeneration)
        {
            Trace.WriteLine("PersonaBotView.SearchRecordingsAsync: a newer search replaced this one, results dropped");
            return;
        }
        Trace.WriteLine($"PersonaBotView.SearchRecordingsAsync: a query of {query.Length} characters: {matches.Count} matches");
        _timeline.Children.Clear();
        if (matches.Count == 0)
        {
            _timeline.Children.Add(new TextBlock
            {
                Text = _platform.ScreenTagger == null
                    ? Loc.Format("No titles or notes match \"{0}\". Visual object search is also available when the optional local vision model is installed.", query)
                    : Loc.Format("No recordings match \"{0}\" in their titles, notes or visual tags.", query),
                Foreground = Brush("#A9B5CC"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }
        foreach (var match in matches)
        {
            foreach (var span in match.Spans)
            {
                var image = new Image { Width = 112, Height = 63, Stretch = Stretch.UniformToFill };
                var path = match.Recording.FramePath(span.Frame);
                if (File.Exists(path)) image.Source = Thumbnail(path);
                var when = match.Recording.Kind == RecordingKind.Screenshot ? "📷"
                    : span.From == span.To ? RecordingTags.Clock(span.From) : $"{RecordingTags.Clock(span.From)}–{RecordingTags.Clock(span.To)}";
                var item = new StackPanel { Spacing = 2 };
                item.Children.Add(new Border { Child = image, BorderThickness = new Thickness(1.5), BorderBrush = Brush("#F59E0B"), CornerRadius = new CornerRadius(4), ClipToBounds = true });
                item.Children.Add(new TextBlock { Text = Loc.Format("{0}{1} · {2}", match.Label, (span.Most > 1 ? " ×" + span.Most : ""), when), FontSize = 10, Width = 112, TextTrimming = TextTrimming.CharacterEllipsis });
                item.Children.Add(new TextBlock { Text = Loc.Format("{0:HH:mm} · {1}", match.Recording.StartedAt.ToLocalTime(), match.Recording.Reason), FontSize = 10, Width = 112, Foreground = Brush("#A9B5CC"), TextTrimming = TextTrimming.CharacterEllipsis });
                var button = new Button { Content = item, Padding = new Thickness(2), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
                ToolTip.SetTip(button, Loc.Format("{0} in {1} by {2}: {3}", match.Label, (match.Recording.Kind == RecordingKind.Screenshot ? "a screenshot" : "a recording"), match.Recording.MadeBy, match.Recording.Reason));
                var recordingId = match.Recording.Id;
                var frame = span.Frame;
                button.Click += (_, _) =>
                {
                    Trace.WriteLine($"PersonaBotView.SearchRecordingsAsync: result clicked, {recordingId} frame {frame}");
                    ShowRecording(recordingId, frame);
                };
                button.ContextMenu = RecordingMenu(match.Recording, path, frame);
                _timeline.Children.Add(button);
            }
        }
        Dispatcher.UIThread.Post(() => _timelineScroll?.ScrollToHome(), DispatcherPriority.Background);
        Trace.WriteLine($"PersonaBotView.SearchRecordingsAsync exit: {_timeline.Children.Count} results shown");
    }
}
