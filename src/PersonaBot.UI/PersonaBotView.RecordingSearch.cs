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
    /// <summary>
    /// A screenshot's or recording's right-click menu on the timeline: the recording viewer's actions (open it, open its
    /// folder, attach a frame, delete), with the frame shown on the thumbnail as the one attached.
    /// </summary>
    private ContextMenu RecordingMenu(Recording recording, string framePath, int frame = 0)
    {
        ArgumentNullException.ThrowIfNull(recording);
        ArgumentNullException.ThrowIfNull(framePath);
        MenuItem Item(string header, string icon, Action action, bool danger = false) => UiKit.MenuEntry(header, icon, action, danger);
        var items = new List<Control>
        {
            Item(recording.Kind == RecordingKind.Screenshot ? Loc.Text("Open") : Loc.Text("Play"), recording.Kind == RecordingKind.Screenshot ? UiIcons.Camera : UiIcons.Play, () => ShowRecording(recording.Id, frame)),
            Item(Loc.Text("Open folder"), UiIcons.Folder, () => _ = OpenRecordingFolderAsync(recording))
        };
        if (File.Exists(framePath)) items.Add(Item(Loc.Text("Attach to message"), UiIcons.Attach, () => AttachRecordingFrame(framePath)));
        items.Add(new Separator());
        items.Add(Item(recording.Kind == RecordingKind.Screenshot ? Loc.Text("Delete screenshot…") : Loc.Text("Delete recording…"), UiIcons.Delete, () => ConfirmDeleteRecording(recording), danger: true));
        return new ContextMenu { ItemsSource = items };
    }

    private async Task<bool> OpenRecordingFolderAsync(Recording recording)
    {
        ArgumentNullException.ThrowIfNull(recording);
        Trace.WriteLine($"PersonaBotView.OpenRecordingFolderAsync enter: {recording.Folder}");
        var launcher = TopLevel.GetTopLevel(this)?.Launcher;
        if (launcher == null) Trace.TraceWarning("PersonaBotView.OpenRecordingFolderAsync: no launcher, folder not opened");
        var launched = launcher != null && await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(recording.Folder));
        Trace.WriteLine($"PersonaBotView.OpenRecordingFolderAsync exit: launched={launched}");
        return launched;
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
            SetStatus(Loc.Format("Couldn't attach it: {0}", ex.Message));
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
            if (count > 0) Dispatcher.UIThread.Post(() =>
            {
                if (recording.ChatId == _chatStore?.ActiveId) _refreshRecordingLibrary?.Invoke();
            });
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


}
