using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.Interactivity;

namespace PersonaBot;

/// <summary>
/// Screenshots and screen recordings on a timeline (RECORDINGS.md). The bots capture evidence with
/// cu_snapshot and cu_record, each with a reason; the person can too, from the desktop toolbar. Frames
/// show the desktop as the person sees it, marks and pointer included. The strip under the desktop lists
/// the active bot's recordings, oldest to newest; a click opens the viewer, which plays recordings.
/// </summary>
public sealed partial class PersonaBotView
{
    private RecordingStore? _recordings;
    private ScreenRecording? _recording;
    private readonly StackPanel _timeline = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private ScrollViewer? _timelineScroll;
    private readonly TextBlock _timelineEmpty = new()
    {
        Text = Loc.Text("Screenshots and recordings, by the bots or you, appear here with why they were taken."),
        Foreground = new SolidColorBrush(Color.Parse("#76839D")), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0)
    };
    private readonly Button _snapshotButton = new() { Content = Loc.Text("📷 Snapshot") };
    private readonly Button _recordButton = new() { Content = Loc.Text("⏺ Record") };
    private DispatcherTimer? _recordingTicker;
    private FloatingWindow? _recordingWindow;
    private bool _capturingFrame;

    /// <summary>The timeline strip under the desktop: a row of thumbnails that scrolls sideways.</summary>
    private Control BuildTimelineStrip()
    {
        Trace.WriteLine("PersonaBotView.BuildTimelineStrip enter");
        _timelineScroll = new ScrollViewer
        {
            Content = _timeline, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Height = 92, Padding = new Thickness(0, 0, 0, 6)
        };
        _timeline.Children.Add(_timelineEmpty);
        _snapshotButton.Click += async (_, _) => await PersonSnapshotAsync();
        _recordButton.Click += async (_, _) => await TogglePersonRecordingAsync();
        ToolTip.SetTip(_snapshotButton, Loc.Text("Save a screenshot to the timeline (with the bots' marks and your drawing)"));
        ToolTip.SetTip(_recordButton, Loc.Text("Record the desktop to the timeline"));
        _snapshotButton.IsEnabled = _recordButton.IsEnabled = false;
        Trace.WriteLine("PersonaBotView.BuildTimelineStrip exit");
        var strip = new DockPanel();
        var browse = new StackPanel { Spacing = 5, Margin = new Thickness(0, 0, 8, 0) };
        browse.Children.Add(Button(Loc.Text("Recordings"), ShowRecordingLibrary));
        var arrows = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        void Scroll(double distance)
        {
            var offset = _timelineScroll.Offset;
            _timelineScroll.Offset = new Vector(offset.X + distance, offset.Y);
        }
        arrows.Children.Add(IconAction(UiIcons.ChevronLeft, Loc.Text("Earlier recordings"), () => Scroll(-240), small: true));
        arrows.Children.Add(IconAction(UiIcons.ChevronRight, Loc.Text("Later recordings"), () => Scroll(240), small: true));
        browse.Children.Add(arrows);
        _timelineScroll.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (e.Delta.Y == 0 || _timelineScroll.Extent.Width <= _timelineScroll.Viewport.Width) return;
            Scroll(-e.Delta.Y * 114);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        DockPanel.SetDock(browse, Dock.Left); strip.Children.Add(browse);
        strip.Children.Add(_timelineScroll);
        return new Border { Child = strip, Margin = new Thickness(12, 6, 12, 0), Padding = new Thickness(6, 6, 6, 0), CornerRadius = new CornerRadius(8), Background = Brush("#0E1628") };
    }

    /// <summary>Connects the bots' tools to the timeline once the desktop is running.</summary>
    private void InitializeRecordings(GuestTools tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        if (_preview)
        {
            Trace.WriteLine("PersonaBotView.InitializeRecordings: preview, no timeline");
            return;
        }
        Trace.WriteLine($"PersonaBotView.InitializeRecordings enter: store open={_recordings != null}");
        _recordings ??= new RecordingStore();
        tools.Recorder = new ViewRecorder(this);
        tools.RecordingSearch = new ViewRecordingSearch(this);
        tools.Recordings = _recordings;
        tools.RecordingClassificationChanged += () => Dispatcher.UIThread.Post(RefreshTimeline);
        _ = TagUntaggedRecordingsAsync();
        _snapshotButton.IsEnabled = _recordButton.IsEnabled = true;
        RefreshTimeline();
        Trace.WriteLine("PersonaBotView.InitializeRecordings exit");
    }

    /// <summary>Reloads the strip: the active bot's recordings, newest at the right, scrolled to the end.</summary>
    private void RefreshTimeline()
    {
        if (_recordings == null)
        {
            Trace.WriteLine("PersonaBotView.RefreshTimeline: no recording store yet");
            return;
        }
        var items = _chatStore?.ActiveId is { } chatId ? _recordings.List(null, limit: 24, chatId: chatId) : [];
        Trace.WriteLine($"PersonaBotView.RefreshTimeline: {items.Count} for {_persona.Id}");
        _timeline.Children.Clear();
        if (items.Count == 0) _timeline.Children.Add(_timelineEmpty);
        foreach (var recording in items) _timeline.Children.Add(TimelineItem(recording));
        Dispatcher.UIThread.Post(() => _timelineScroll?.ScrollToEnd(), DispatcherPriority.Background);
        _refreshRecordingLibrary?.Invoke();
    }

    private Control TimelineItem(Recording recording)
    {
        var live = _recording != null && _recording.Recording.Id == recording.Id && !_recording.IsStopped;
        var image = new Image { Width = 112, Height = 63, Stretch = Stretch.UniformToFill };
        var frame = recording.Kind == RecordingKind.Video && recording.FrameCount > 1 ? recording.FramePath(Math.Max(1, recording.FrameCount / 2)) : recording.FramePath(1);
        if (File.Exists(frame)) image.Source = Thumbnail(frame);
        var badge = new Border
        {
            Background = Brush(live ? "#DC2626" : "#000000CC"), CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 1),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(3),
            Child = new TextBlock
            {
                Text = recording.Kind == RecordingKind.Screenshot ? "📷" : live ? Loc.Text("● REC") : "▶ " + Clock(recording.Duration),
                FontSize = 10, Foreground = Brushes.White
            }
        };
        var picture = new Grid { Width = 112, Height = 63 };
        picture.Children.Add(new Border { Background = Brush("#1B263B") });
        picture.Children.Add(image);
        picture.Children.Add(badge);
        var words = new StackPanel { Width = 112, Spacing = 0 };
        words.Children.Add(new TextBlock { Text = Loc.Format("{0:HH:mm} · {1}", recording.StartedAt.ToLocalTime(), MadeByLabel(recording.MadeBy)), FontSize = 10, Foreground = Brush("#A9B5CC"), TextTrimming = TextTrimming.CharacterEllipsis });
        words.Children.Add(new TextBlock { Text = recording.Reason, FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis });
        var item = new StackPanel { Spacing = 2 };
        item.Children.Add(new Border { Child = picture, BorderThickness = new Thickness(1.5), BorderBrush = Brush(live ? "#DC2626" : "#2A3853"), CornerRadius = new CornerRadius(4), ClipToBounds = true });
        item.Children.Add(words);
        var button = new Button { Content = item, Padding = new Thickness(2), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        ToolTip.SetTip(button, Loc.Format(recording.Kind == RecordingKind.Screenshot ? "Screenshot by {0}, {1:d MMM HH:mm:ss}" : "Recording by {0}, {1:d MMM HH:mm:ss}", MadeByLabel(recording.MadeBy), recording.StartedAt.ToLocalTime()) + "\n" + recording.Reason + (recording.Summary is { } summary ? "\n\n" + summary : ""));
        button.Click += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.TimelineItem: {recording.Id} clicked ({recording.Kind}, live={live})");
            ShowRecording(recording.Id);
        };
        button.ContextMenu = RecordingMenu(recording, frame);
        return button;
    }

    private static Bitmap? Thumbnail(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, 224);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Trace.WriteLine($"PersonaBotView.Thumbnail: {path}: {ex.Message}");
            return null;
        }
    }

    private static string Clock(TimeSpan time) => time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");

    /// <summary>
    /// One frame as the person sees it, as a JPEG: rendered on the UI thread, encoded off it. While the
    /// view is frozen, <paramref name="screenPng"/> is the live capture to draw instead.
    /// </summary>
    private async Task<(byte[]? Jpeg, long MarkSequence)> CaptureJpegAsync(byte[]? screenPng = null, GuestDisplayFrame? rawFrame = null)
    {
        // Stream buffers are borrowed: render an owned snapshot before the receiver advances.
        if (screenPng == null && rawFrame == null && !_displayActive && _vm != null)
            screenPng = await _vm.CaptureAsync(_lifetime.Token);
        var (frame, sequence) = Dispatcher.UIThread.CheckAccess() ? Capture() : await Dispatcher.UIThread.InvokeAsync(Capture);
        if (frame is not { } pixels) return (null, sequence);
        return (await Task.Run(() => DesktopSurface.EncodeFrameJpeg(pixels)), sequence);

        ((byte[] Pixels, int Width, int Height, bool Rgba)? Frame, long Sequence) Capture() =>
            (_screen.CaptureFrame(screenPng, rawFrame), _screen.AiMarkSequence);
    }

    /// <summary>Called by the screen feed for every new capture: adds it to the recording, if one is running.</summary>
    private async Task RecordFrameAsync(byte[]? screenPng = null, GuestDisplayFrame? rawFrame = null)
    {
        var recording = _recording;
        if (recording == null || recording.IsStopped || _capturingFrame) return;
        _capturingFrame = true;
        try
        {
            if ((await CaptureJpegAsync(screenPng, rawFrame)).Jpeg is { } jpeg) await Task.Run(() => recording.AddFrame(jpeg));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.WriteLine($"PersonaBotView.RecordFrameAsync: frame lost: {ex.Message}");
        }
        finally
        {
            _capturingFrame = false;
        }
    }

    private async Task<Recording> SnapshotAsync(string reason, string madeBy, bool clearAiMarks = false,
        RecordingClassification classification = default, string? chatId = null)
    {
        Trace.WriteLine($"PersonaBotView.SnapshotAsync enter: by {madeBy}");
        var store = _recordings ?? throw new InvalidOperationException(Loc.Text("The timeline isn't ready yet."));
        var (persona, chat) = RecordingOwner(chatId);
        var (jpeg, markSequence) = await CaptureJpegAsync();
        if (jpeg == null) throw new InvalidOperationException(Loc.Text("Wait for the desktop to appear before taking a screenshot."));
        RecordingOwner(chat);
        var saved = await Task.Run(() => store.AddScreenshot(jpeg, reason, madeBy, persona, chat, classification));
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (clearAiMarks) _screen.ClearAiMarksThrough(markSequence);
            RefreshTimeline();
        });
        _ = TagRecordingAsync(saved);
        Trace.WriteLine($"PersonaBotView.SnapshotAsync exit: {saved.Id}");
        return saved;
    }

    private async Task<Recording> StartRecordingAsync(string reason, string madeBy, RecordingClassification classification = default, string? chatId = null)
    {
        Trace.WriteLine($"PersonaBotView.StartRecordingAsync enter: by {madeBy}");
        if (_recordings == null) Trace.TraceWarning("PersonaBotView.StartRecordingAsync: refused, the timeline isn't ready");
        var store = _recordings ?? throw new InvalidOperationException(Loc.Text("The timeline isn't ready yet."));
        var (persona, chat) = RecordingOwner(chatId);
        if (_recording is { IsStopped: false } running)
        {
            Trace.TraceWarning($"PersonaBotView.StartRecordingAsync: refused, {running.Recording.Id} by {running.Recording.MadeBy} is already running");
            throw new InvalidOperationException(Loc.Format("A recording is already running (\"{0}\", by {1}).", running.Recording.Reason, MadeByLabel(running.Recording.MadeBy)));
        }
        if (_vm == null)
        {
            Trace.TraceWarning("PersonaBotView.StartRecordingAsync: refused, the machine isn't running");
            throw new InvalidOperationException(Loc.Text("The Linux computer isn't running."));
        }
        var recording = store.StartVideo(reason, madeBy, persona, chat, classification);
        Trace.WriteLine($"PersonaBotView.StartRecordingAsync: {recording.Recording.Id} started for {_persona.Id}, chat {_chatStore?.ActiveId}");
        recording.Stopped += finished => Dispatcher.UIThread.Post(() => RecordingStopped(finished));
        _recording = recording;
        WakeDisplay();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            UpdateToolbarLooks();
            _recordingTicker ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => TickRecording());
            _recordingTicker.Start();
            RefreshTimeline();
        });
        // The first frame now, so even a very short recording has one.
        if ((await CaptureJpegAsync()).Jpeg is { } first) recording.AddFrame(first);
        Trace.WriteLine($"PersonaBotView.StartRecordingAsync exit: {recording.Recording.Id}");
        return recording.Recording;
    }

    private async Task<Recording?> StopRecordingAsync(string? summary, string? chatId = null)
    {
        var recording = _recording;
        if (recording == null || recording.IsStopped)
        {
            Trace.WriteLine("PersonaBotView.StopRecordingAsync: no recording running");
            return null;
        }
        if (!string.IsNullOrEmpty(chatId) && recording.Recording.ChatId != chatId)
            throw new InvalidOperationException(Loc.Text("This chat has no active recording."));
        Trace.WriteLine($"PersonaBotView.StopRecordingAsync enter: {recording.Recording.Id}, summary={summary != null}");
        // The last frame shows how it ended.
        if ((await CaptureJpegAsync()).Jpeg is { } last) recording.AddFrame(last);
        var stopped = recording.Stop(summary);
        Trace.WriteLine($"PersonaBotView.StopRecordingAsync exit: {stopped?.Id}, {stopped?.FrameCount} frames");
        return stopped;
    }

    private (string Persona, string Chat) RecordingOwner(string? requestedChat)
    {
        var chatId = _chatStore?.ActiveId;
        if (_switchingChat || chatId == null || (!string.IsNullOrEmpty(requestedChat) && requestedChat != chatId))
            throw new InvalidOperationException(Loc.Text("Open this chat to capture its desktop."));
        return (_persona.Id, chatId);
    }

    /// <summary>Who made a recording, as the person reads it: their own are saved under "You", the bots' under the bot's name.</summary>
    private static string MadeByLabel(string madeBy) => madeBy == "You" ? Loc.Text("You") : madeBy;

    /// <summary>Stops a running recording because something outside it ended (the machine stopped, another bot took over).</summary>
    private void StopRecordingFor(string why)
    {
        if (_recording is not { IsStopped: false } recording) return;
        Trace.WriteLine($"PersonaBotView.StopRecordingFor: {why}");
        recording.Stop(Loc.Format("Stopped: {0}", why));
    }

    private void RecordingStopped(Recording finished)
    {
        Trace.WriteLine($"PersonaBotView.RecordingStopped: {finished.Id}, {finished.FrameCount} frames");
        if (ReferenceEquals(_recording?.Recording.Id, finished.Id) || _recording?.Recording.Id == finished.Id) _recording = null;
        _ = TagRecordingAsync(finished);
        _recordingTicker?.Stop();
        UpdateToolbarLooks();
        RefreshTimeline();
    }

    private void TickRecording()
    {
        if (_recording is not { IsStopped: false } recording)
        {
            _recordingTicker?.Stop();
            return;
        }
        UpdateToolbarLooks();
    }

    private async Task PersonSnapshotAsync()
    {
        Trace.WriteLine("PersonaBotView.PersonSnapshotAsync enter: the person pressed Snapshot");
        try
        {
            await SnapshotAsync(Loc.Text("Taken by you"), "You");
            SetStatus(Loc.Text("Saved a screenshot to the timeline."));
            Trace.WriteLine("PersonaBotView.PersonSnapshotAsync exit: saved");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException)
        {
            Trace.TraceWarning($"PersonaBotView.PersonSnapshotAsync exit: not saved: {ex.Message}");
            SetStatus(Loc.Format("Screenshot not saved: {0}", ex.Message));
        }
    }

    private async Task TogglePersonRecordingAsync()
    {
        Trace.WriteLine($"PersonaBotView.TogglePersonRecordingAsync enter: recording running={_recording is { IsStopped: false }}");
        try
        {
            if (_recording is { IsStopped: false })
            {
                var saved = await StopRecordingAsync(null);
                if (saved != null) SetStatus(Loc.Format("Saved a {0} recording to the timeline.", Clock(saved.Duration)));
                Trace.WriteLine($"PersonaBotView.TogglePersonRecordingAsync exit: stopped, saved={saved?.Id}");
                return;
            }
            await StartRecordingAsync(Loc.Text("Recorded by you"), "You");
            SetStatus(Loc.Text("Recording the desktop to the timeline: press ■ Stop when done."));
            Trace.WriteLine("PersonaBotView.TogglePersonRecordingAsync exit: started");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException)
        {
            Trace.TraceWarning($"PersonaBotView.TogglePersonRecordingAsync exit: failed: {ex.Message}");
            SetStatus(Loc.Format("Recording: {0}", ex.Message));
        }
    }

    /// <summary>The viewer: the screenshot, or the recording with play, pause and a scrubber; why it was made; and its actions.</summary>
    /// <param name="startFrame">The recording's frame number to open at (a search result's); the first when 0.</param>
    private void ShowRecording(string id, int startFrame = 0)
    {
        Trace.WriteLine($"PersonaBotView.ShowRecording enter: {id} at frame {startFrame}");
        var recording = _recordings?.Get(id);
        if (recording == null || recording.ChatId != _chatStore?.ActiveId)
        {
            Trace.WriteLine($"PersonaBotView.ShowRecording exit: {id} no longer exists, refreshing the timeline");
            RefreshTimeline();
            return;
        }
        var content = BuildRecordingViewer(recording, startFrame, out _);
        _recordingWindow ??= new FloatingWindow(_floatLayer, Loc.Text("Recording"), _settings.RecordingWindowWidth, _settings.RecordingWindowHeight,
            _settings.RecordingWindowX, _settings.RecordingWindowY, () =>
            {
                (_settings.RecordingWindowWidth, _settings.RecordingWindowHeight, _settings.RecordingWindowX, _settings.RecordingWindowY) =
                    (_recordingWindow!.Width, _recordingWindow.Height, _recordingWindow.X, _recordingWindow.Y);
                SaveChatPreferences();
            });
        _recordingWindow.Title = recording.Kind == RecordingKind.Screenshot ? Loc.Text("Screenshot") : Loc.Text("Recording");
        if (_platform.PreferCompactLayout || _floatLayer.Parent == null) ShowModal(_recordingWindow.Title, content, 900);
        else _recordingWindow.Show(content);
    }

    private Control BuildRecordingViewer(Recording recording, int startFrame, out Func<bool> hasUnsavedDetails, Action? returnToLibrary = null)
    {
        var frames = recording.Frames().Where(f => File.Exists(recording.FramePath(f.Index))).ToList();
        Trace.WriteLine($"PersonaBotView.ShowRecording: {recording.Kind} by {recording.MadeBy}, {frames.Count} of {recording.FrameCount} frames on disk, live={recording.IsLive}");
        var content = new DockPanel();
        var info = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 8) };
        info.Children.Add(new TextBlock
        {
            Text = Loc.Format(recording.Kind == RecordingKind.Screenshot ? "Screenshot by {0} · {1:dddd d MMM, HH:mm:ss}" : "Recording by {0} · {1:dddd d MMM, HH:mm:ss}", MadeByLabel(recording.MadeBy), recording.StartedAt.ToLocalTime()) + (recording.Kind == RecordingKind.Video ? Loc.Format(" · {0}, {1} frames", Clock(recording.Duration), recording.FrameCount) : ""),
            FontSize = 12, Foreground = Brush("#A9B5CC")
        });
        info.Children.Add(new SelectableTextBlock { Text = Loc.Format("Why: {0}", recording.Reason), TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold });
        if (recording.Summary is { } summary) info.Children.Add(new SelectableTextBlock { Text = Loc.Format("What it shows: {0}", summary), TextWrapping = TextWrapping.Wrap });
        info.Children.Add(BuildRecordingDetailsEditor(recording, out hasUnsavedDetails));
        if (recording.IsLive) info.Children.Add(new TextBlock { Text = Loc.Text("Still recording: reopen it after it stops to see all of it."), FontSize = 12, Foreground = Brush("#FCA5A5") });
        var details = new ScrollViewer { Content = info, MaxHeight = 240, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        DockPanel.SetDock(details, Dock.Top);
        content.Children.Add(details);
        // Open folder, Attach to message and Delete: a quiet icon bar like the rest of the app.
        var actions = new WrapPanel { ItemSpacing = 2, LineSpacing = 2 };
        var actionBar = UiKit.Bar(actions);
        actionBar.HorizontalAlignment = HorizontalAlignment.Left; actionBar.Margin = new Thickness(0, 8, 0, 0);
        UiKit.QuietButtons(actionBar);
        var image = new Image { Stretch = Stretch.Uniform };
        // xidentify: what the local model saw in the frame on screen.
        var tagsByFrame = RecordingTags.Read(recording).GroupBy(f => f.Frame).ToDictionary(g => g.Key, g => g.Last());
        var seen = new TextBlock { FontSize = 12, Foreground = Brush("#F59E0B"), TextWrapping = TextWrapping.Wrap, IsVisible = tagsByFrame.Count > 0 };
        info.Children.Add(seen);
        void ShowSeen(int frameIndex)
        {
            if (tagsByFrame.Count == 0) return;
            seen.Text = RecordingFrameLabel(tagsByFrame.GetValueOrDefault(frameIndex));
        }
        string? shownPath = null;
        DispatcherTimer? playback = null;
        if (frames.Count > 1)
        {
            var slider = new Slider { Minimum = 0, Maximum = frames.Count - 1, Value = 0, SmallChange = 1, LargeChange = 10, VerticalAlignment = VerticalAlignment.Center };
            var time = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0), FontSize = 12 };
            var play = Button(Loc.Text("Play"), () => { }, ButtonKind.Primary, UiIcons.Play);
            int[] delaysMs = [100, 250, 500, 1000, 2000, 5000];
            var delay = RecordingPicker(Loc.Text("Frame delay"),
                [Loc.Text("Skip long pauses"), Loc.Text("Recorded timing"), .. delaysMs.Select(ms => Loc.Format("{0} ms", ms))]);
            ToolTip.SetTip(delay, Loc.Text("Frame delay"));
            TimeSpan? fixedDelay = null;
            var playbackOffsets = RecordingPlaybackOffsets(frames);
            var position = 0;
            void ShowFrame(int index)
            {
                position = Math.Clamp(index, 0, frames.Count - 1);
                (image.Source as Bitmap)?.Dispose();
                image.Source = null;
                shownPath = recording.FramePath(frames[position].Index);
                try { image.Source = new Bitmap(shownPath); }
                catch (Exception ex) when (ex is IOException or ArgumentException)
                {
                    shownPath = null;
                    Trace.WriteLine($"ShowRecording: frame {position}: {ex.Message}");
                }
                time.Text = $"{Clock(frames[position].Offset)} / {Clock(frames[^1].Offset)}";
                ShowSeen(frames[position].Index);
            }
            playback = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            var started = new Stopwatch();
            var startOffset = TimeSpan.Zero;
            void RestartPlaybackClock()
            {
                startOffset = playbackOffsets[position];
                started.Restart();
            }
            delay.SelectionChanged += (_, _) =>
            {
                var selected = delay.SelectedIndex;
                if (selected < 0) return;
                fixedDelay = selected >= 2 ? TimeSpan.FromMilliseconds(delaysMs[selected - 2]) : null;
                playbackOffsets = RecordingPlaybackOffsets(frames, fixedDelay, skipLongPauses: selected == 0);
                RestartPlaybackClock();
            };
            playback.Tick += (_, _) =>
            {
                var now = startOffset + started.Elapsed;
                var next = position;
                while (next + 1 < playbackOffsets.Length && playbackOffsets[next + 1] <= now)
                {
                    next++;
                    if (fixedDelay.HasValue) break;
                }
                if (next != position)
                {
                    ShowFrame(next);
                    slider.Value = next;
                    if (fixedDelay.HasValue) RestartPlaybackClock();
                }
                if (position >= frames.Count - 1) { playback.Stop(); UiKit.SetText(play, Loc.Text("Play"), UiIcons.Play, iconColour: "ON_ACCENT"); }
            };
            play.Click += (_, _) =>
            {
                Trace.WriteLine($"PersonaBotView.ShowRecording: {(playback.IsEnabled ? "Pause" : "Play")} clicked at frame {position} of {frames.Count}");
                if (playback.IsEnabled) { playback.Stop(); UiKit.SetText(play, Loc.Text("Play"), UiIcons.Play, iconColour: "ON_ACCENT"); return; }
                if (position >= frames.Count - 1) { ShowFrame(0); slider.Value = 0; }
                RestartPlaybackClock();
                playback.Start(); UiKit.SetText(play, Loc.Text("Pause"), UiIcons.Pause, iconColour: "ON_ACCENT");
            };
            slider.PropertyChanged += (_, e) =>
            {
                if (e.Property != RangeBase.ValueProperty) return;
                var index = (int)Math.Round(slider.Value);
                if (index == position) return;
                ShowFrame(index);
                RestartPlaybackClock();
            };
            var buttons = new WrapPanel { ItemSpacing = 6, LineSpacing = 4, Children = { play, delay } };
            var scrubber = new DockPanel();
            DockPanel.SetDock(time, Dock.Right);
            scrubber.Children.Add(time);
            scrubber.Children.Add(slider);
            var controls = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Children = { scrubber, buttons } };
            DockPanel.SetDock(actionBar, Dock.Bottom); content.Children.Add(actionBar);
            DockPanel.SetDock(controls, Dock.Bottom); content.Children.Add(controls);
            var start = Math.Max(0, frames.FindIndex(f => f.Index == startFrame));
            ShowFrame(start);
            slider.Value = start;
        }
        else
        {
            DockPanel.SetDock(actionBar, Dock.Bottom); content.Children.Add(actionBar);
            if (frames.Count == 1) { shownPath = recording.FramePath(frames[0].Index); image.Source = new Bitmap(shownPath); ShowSeen(frames[0].Index); }
            else info.Children.Add(new TextBlock { Text = Loc.Text("No frames were recorded."), Foreground = Brush("#FBBF24") });
        }
        content.Children.Add(new Border { Child = image, Background = Brushes.Black, CornerRadius = new CornerRadius(6), ClipToBounds = true });
        actions.Children.Add(ToolButton(UiIcons.Folder, Loc.Text("Open folder"), Loc.Text("Open this recording's folder in Explorer"), async () => await OpenRecordingFolderAsync(recording)));
        // The frame on screen now (a recording's current frame), to show the bot or ask about it.
        if (frames.Count >= 1) actions.Children.Add(ToolButton(UiIcons.Attach, Loc.Text("Attach to message"), Loc.Text("Attach the frame on screen to your next message"), () => { Trace.WriteLine($"PersonaBotView.ShowRecording: Attach clicked for {recording.Id}, frame shown={shownPath != null}"); if (shownPath != null) AttachRecordingFrame(shownPath); }));
        actions.Children.Add(ToolButton(UiIcons.Delete, Loc.Text("Delete…"), Loc.Text("Delete this recording and its frames"),
            () => ConfirmDeleteRecording(recording, returnToLibrary), "#F87171"));
        content.DetachedFromVisualTree += (_, _) =>
        {
            playback?.Stop();
            (image.Source as Bitmap)?.Dispose();
            image.Source = null;
        };
        return content;
    }

    internal static TimeSpan[] RecordingPlaybackOffsets(IReadOnlyList<(int Index, TimeSpan Offset)> frames,
        TimeSpan? fixedDelay = null, bool skipLongPauses = true)
    {
        // The guest can go quiet for tens of seconds between frames. Shorten those holds
        // during playback while keeping the recorded times for the scrubber and clock.
        var longestHold = TimeSpan.FromSeconds(2);
        var offsets = new TimeSpan[frames.Count];
        for (var i = 1; i < frames.Count; i++)
        {
            var recordedGap = frames[i].Offset - frames[i - 1].Offset;
            var gap = fixedDelay ?? (skipLongPauses && recordedGap > longestHold ? longestHold : recordedGap);
            offsets[i] = offsets[i - 1] + gap;
        }
        return offsets;
    }

    private static string RecordingFrameLabel(FrameTags? frame)
    {
        if (frame == null) return Loc.Text("This frame isn't tagged yet.");
        var objects = frame.Tags.Where(tag => tag.Kind == "object").GroupBy(tag => tag.Label)
            .Select(group => group.Count() > 1 ? $"{group.Key} ×{group.Count()}" : group.Key);
        return Loc.Format("Seen here: {0} · {1} controls", string.Join(", ", objects.DefaultIfEmpty(Loc.Text("no objects"))),
            frame.Tags.Count(tag => tag.Kind == "ui"));
    }

    /// <summary>
    /// Exports this chat as an issue report (RECORDINGS.md §7) under Reports/ in the data folder, then opens
    /// it in the browser. Building it (embedding and scaling frames) runs off the UI thread.
    /// </summary>
    private async Task ExportReportAsync()
    {
        Trace.WriteLine("PersonaBotView.ExportReportAsync enter");
        var chatId = _chatStore?.ActiveId;
        var chatTitle = _chatStore?.Chats.FirstOrDefault(c => c.Id == chatId)?.Title ?? Loc.Text("Testing chat");
        if (_entries.Count == 0)
        {
            Trace.WriteLine($"PersonaBotView.ExportReportAsync: chat {chatId} has no entries");
            SetStatus(Loc.Text("There's nothing in this chat to report yet."));
            Trace.WriteLine("PersonaBotView.ExportReportAsync exit: empty chat");
            return;
        }
        // This chat's evidence only; the timeline shows the bot's from every chat.
        var recordings = chatId == null || _preview ? [] : (_recordings ?? new RecordingStore()).List(_persona.Id, limit: 1000).Where(r => r.ChatId == chatId).ToList();
        var input = new IssueReportInput(_persona.Name, chatTitle, _machine?.Name, _entries.ToList(), recordings, DateTimeOffset.Now);
        Trace.WriteLine($"PersonaBotView.ExportReportAsync: chat {chatId}, {_entries.Count} entries, {recordings.Count} recordings");
        SetStatus(Loc.Format("Making the report: {0} screenshot(s) and recording(s)…", recordings.Count));
        try
        {
            var files = await Task.Run(() => IssueReport.Write(input, Path.Combine(Settings.Root, "Reports")));
            SetStatus(Loc.Format("Report saved with {0} finding(s): {1}", files.Findings, files.Folder));
            var launcher = (_chatWindow ?? TopLevel.GetTopLevel(this))?.Launcher;
            if (launcher == null) Trace.WriteLine("PersonaBotView.ExportReportAsync: no launcher, the report is not opened");
            if (launcher != null && !await launcher.LaunchFileInfoAsync(new FileInfo(files.Html)))
            {
                Trace.WriteLine("PersonaBotView.ExportReportAsync: the page didn't open, opening its folder");
                await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(files.Folder));
            }
            Trace.WriteLine($"PersonaBotView.ExportReportAsync exit: {files.Html}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus(Loc.Format("Couldn't make the report: {0}", ex.Message));
            Trace.TraceWarning($"PersonaBotView.ExportReportAsync failed: {ex}");
        }
    }

    /// <summary>Attaches a timeline frame to the next message. Frames are JPEG; attachments go to the provider as PNG.</summary>
    private void StageImageAttachment(byte[] jpeg)
    {
        ArgumentNullException.ThrowIfNull(jpeg);
        Trace.WriteLine($"PersonaBotView.StageImageAttachment enter: {jpeg.Length} bytes of JPEG");
        using var bitmap = Automaton.Core.Services.ComputerUse.SkiaImages.Decode(jpeg);
        SetAttachment(Automaton.Core.Services.ComputerUse.SkiaImages.EncodePng(bitmap), Loc.Text("Screenshot from the timeline attached"));
        _prompt.Focus();
        Trace.WriteLine("PersonaBotView.StageImageAttachment exit");
    }

    private void ConfirmDeleteRecording(Recording recording, Action? finished = null)
    {
        ArgumentNullException.ThrowIfNull(recording);
        if (recording.IsLive)
        {
            Trace.WriteLine($"PersonaBotView.ConfirmDeleteRecording: {recording.Id} is still recording, not deleted");
            SetStatus(Loc.Text("Stop the recording before deleting it."));
            return;
        }
        Trace.WriteLine($"PersonaBotView.ConfirmDeleteRecording: asking about {recording.Id}");
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = Loc.Format(recording.Kind == RecordingKind.Screenshot
            ? "Delete this screenshot (\"{0}\")? It can't be undone."
            : "Delete this recording (\"{0}\")? It can't be undone.", recording.Reason), TextWrapping = TextWrapping.Wrap });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var delete = Button(Loc.Text("Delete"), () =>
        {
            CloseModal();
            Trace.WriteLine($"PersonaBotView.ConfirmDeleteRecording: deleting {recording.Id}");
            _recordingWindow?.Close();
            try
            {
                _recordings?.Delete(recording.Id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
            {
                Trace.TraceWarning($"PersonaBotView.ConfirmDeleteRecording: {recording.Id} could not be deleted: {ex.Message}");
                SetStatus(Loc.Format("Couldn't delete it: {0}", ex.Message));
            }
            RefreshTimeline();
            finished?.Invoke();
        });
        UiKit.Kind(delete, ButtonKind.Destroy);
        buttons.Children.Add(delete);
        buttons.Children.Add(Button(Loc.Text("Cancel"), finished ?? CloseModal));
        form.Children.Add(buttons);
        ShowModal(Loc.Text("Delete?"), form, requestClose: finished ?? CloseModal);
    }

    /// <summary>find_in_recordings searches the active bot's recordings, or everyone's.</summary>
    private sealed class ViewRecordingSearch(PersonaBotView view) : IRecordingSearch
    {
        public IReadOnlyList<Recording> Recordings(string chatId) =>
            string.IsNullOrWhiteSpace(chatId) ? [] : view._recordings?.List(null, limit: int.MaxValue, chatId: chatId) ?? [];

        public IScreenTagger? Tagger => view._platform.ScreenTagger;
    }

    /// <summary>The bots' tools reach the timeline through this; it hops to the view's own methods.</summary>
    private sealed class ViewRecorder(PersonaBotView view) : IScreenRecorder
    {
        public Recording? Active => view._recording is { IsStopped: false } running ? running.Recording : null;

        public Task<Recording> SnapshotAsync(string reason, string madeBy, CancellationToken token, RecordingClassification classification = default, string? chatId = null) =>
            view.SnapshotAsync(reason, madeBy, clearAiMarks: true, classification, chatId);

        public Task<Recording> StartAsync(string reason, string madeBy, CancellationToken token, RecordingClassification classification = default, string? chatId = null) =>
            view.StartRecordingAsync(reason, madeBy, classification, chatId);

        public Task<Recording?> StopAsync(string? summary, CancellationToken token, string? chatId = null) => view.StopRecordingAsync(summary, chatId);
    }
}
