using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// The chat's message queue (after Automaton's): while PersonaBot is running and not paused, Send adds
/// the message to a strip above the composer instead of being refused. Each waiting message can be
/// cancelled, or made immediate, which moves it to the front and stops the current run so it goes
/// next. When a run ends the next message starts, unless the operator pressed Stop: then the queue is
/// held until they make one immediate or send something new. While the AI is paused, Send still hands
/// the message straight to the running instruction as guidance.
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly ChatQueue _queue = new();
    private readonly Border _queueStrip = new()
    {
        IsVisible = false, Margin = new Thickness(12, 0), Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(8),
        Background = Brush("#111A2E"), BorderBrush = Brush("#2A3853"), BorderThickness = new Thickness(1)
    };
    // True after Stop (or reopening a chat that had a queue): finishing a run doesn't start the next message.
    private bool _queueHeld;
    // True while a run is being stopped so an immediate message can go next.
    private bool _immediatePending;

    private void InitializeQueue()
    {
        Trace.WriteLine("PersonaBotView.InitializeQueue enter");
        _queue.Changed += () => Dispatcher.UIThread.Post(RefreshQueueStrip);
        Trace.WriteLine("PersonaBotView.InitializeQueue exit");
    }

    private void StopCurrentRun()
    {
        Trace.WriteLine($"PersonaBotView.StopCurrentRun: run active={_run != null}, queue held with {_queue.Count} waiting");
        _queueHeld = true;
        _run?.Cancel();
        NotifyRunChanged(_current);
    }

    /// <summary>Whether the composer can take a message now (to send, queue or pass as guidance).</summary>
    private bool ComposerReady => !_preview && !_closing && !_switchingChat && !_snapshotBusy && _chat != null;

    /// <summary>Send is "Queue" while the AI is busy and not paused; the hint says what Enter will do.</summary>
    private void UpdateSendEnabled()
    {
        _send.IsEnabled = ComposerReady;
        _refreshSafeMode?.Invoke();
        var queues = _run != null && !_pauseReady;
        if (queues) UiKit.SetText(_send, Loc.Text("Queue"), UiIcons.Plus, iconColour: "ON_ACCENT"); else UiKit.SetText(_send, Loc.Text("Send"), UiIcons.Send, filledIcon: true, iconColour: "ON_ACCENT");
        ToolTip.SetTip(_send, queues ? Loc.Text("PersonaBot is busy: this message waits in the queue and runs next.") : null);
        ApplyComposerHint();
    }

    private void ApplyComposerHint()
    {
        var multiline = _multiline.IsChecked == true;
        var queues = _run != null && !_pauseReady;
        var hint = multiline
            ? (queues ? Loc.Text("Enter: new line · Queue or Ctrl+S") : Loc.Text("Enter: new line · Send or Ctrl+S"))
            : (queues ? Loc.Text("Enter to queue") : Loc.Text("Enter to send"));
        _composerHint.Text = _suggestion != null && !_platform.PreferCompactLayout ? Loc.Format("{0} · Tab: use the suggestion", hint) : hint;
        FitComposerHint();
    }

    /// <summary>The hint shows only when it fits whole: "Ente…" helps nobody, and the multiline button's tip says the same.</summary>
    private void FitComposerHint()
    {
        if (_composerHint.Parent is not Control row) return;
        var available = row.Bounds.Width - _multiline.Bounds.Width - 10;
        // Its natural width from the text itself, so the hint isn't re-measured in the middle of layout.
        using var layout = new Avalonia.Media.TextFormatting.TextLayout(_composerHint.Text ?? "", new Typeface(_composerHint.FontFamily, _composerHint.FontStyle, _composerHint.FontWeight), _composerHint.FontSize, null);
        var fits = available > 0 && layout.Width <= available + 0.5;
        // Opacity, not IsVisible, so hiding it never changes the row's layout (and can't loop).
        _composerHint.Opacity = fits ? 1 : 0;
        ToolTip.SetTip(_composerHint, _composerHint.Text);
    }

    private void RefreshQueueStrip()
    {
        var items = _queue.Snapshot();
        Trace.WriteLine($"PersonaBotView.RefreshQueueStrip enter: {items.Count} waiting, held={_queueHeld}");
        _queueStrip.IsVisible = items.Count > 0;
        if (items.Count == 0)
        {
            _queueStrip.Child = null;
            Trace.WriteLine("PersonaBotView.RefreshQueueStrip exit: queue empty, strip hidden");
            return;
        }
        var panel = new StackPanel { Spacing = 6 };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        header.Children.Add(new TextBlock { Text = Loc.Format("Queue ({0})", items.Count), FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Brush("#A78BFA"), VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(new TextBlock
        {
            Text = _queueHeld
                ? Loc.Text("Held · Immediate sends one now, or the queue carries on after your next message.")
                : Loc.Text("Sent in order when PersonaBot finishes. Keep typing."),
            FontSize = 11, Foreground = Brush("#76839D"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        });
        panel.Children.Add(header);
        var list = new StackPanel { Spacing = 4 };
        var number = 1;
        foreach (var item in items)
        {
            list.Children.Add(QueueRow(item, number++));
        }
        panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 150, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        _queueStrip.Child = panel;
        Trace.WriteLine("PersonaBotView.RefreshQueueStrip exit");
    }

    private Control QueueRow(QueuedMessage item, int number)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 8 };
        row.Children.Add(new TextBlock { Text = number + ".", FontSize = 12, Foreground = Brush("#A9B5CC"), VerticalAlignment = VerticalAlignment.Center });
        var preview = new TextBlock
        {
            Text = (item.Image != null ? "🖼 " : "") + (item.Files is { Count: > 0 } ? $"📎{item.Files.Count} " : "") + ChatQueue.Preview(item.Text),
            FontSize = 12, Foreground = Brush("#D7E0F0"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(preview, item.Text);
        Grid.SetColumn(preview, 1); row.Children.Add(preview);
        var cancel = UiKit.TextButton(Loc.Text("Cancel"), small: true);
        cancel.Click += (_, _) => CancelQueued(item.Id);
        ToolTip.SetTip(cancel, Loc.Text("Remove this message from the queue"));
        Grid.SetColumn(cancel, 2); row.Children.Add(cancel);
        var immediate = UiKit.TextButton(Loc.Text("Immediate"), ButtonKind.Primary, small: true);
        immediate.Click += async (_, _) => await (StartQueuedImmediately(item.Id) ?? Task.CompletedTask);
        ToolTip.SetTip(immediate, Loc.Text("Send this next: moves it to the front and stops the current run"));
        Grid.SetColumn(immediate, 3); row.Children.Add(immediate);
        return row;
    }

    private void CancelQueued(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Trace.WriteLine($"PersonaBotView.CancelQueued enter: {id}");
        if (_queue.Cancel(id))
        {
            Trace.WriteLine($"PersonaBotView.CancelQueued: removed, {_queue.Count} still waiting");
            SaveQueueQuietly();
        }
        else
        {
            Trace.WriteLine("PersonaBotView.CancelQueued: it was no longer queued");
        }
        Trace.WriteLine("PersonaBotView.CancelQueued exit");
    }

    private Task? StartQueuedImmediately(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Trace.WriteLine($"PersonaBotView.MakeQueuedImmediateAsync enter: {id}, running={_run != null}");
        if (!_queue.MoveToFront(id))
        {
            Trace.WriteLine("PersonaBotView.MakeQueuedImmediateAsync exit: no longer queued");
            return null;
        }
        _queueHeld = false;
        if (_run != null)
        {
            // The run's finally block starts the front message once the stop has gone through.
            _immediatePending = true;
            AddMessage("PersonaBot", Loc.Text("Stopping the current instruction to run your queued message next."));
            _run.Cancel();
            Trace.WriteLine("PersonaBotView.MakeQueuedImmediateAsync exit: current run cancelled");
            return Task.CompletedTask;
        }
        Trace.WriteLine("PersonaBotView.MakeQueuedImmediateAsync exit: started now");
        return RunNextQueuedAsync();
    }

    /// <summary>After a run ends: start the next waiting message unless the queue is held or the view is busy elsewhere.</summary>
    private void ContinueQueueAfterRun()
    {
        var immediate = _immediatePending;
        _immediatePending = false;
        var go = _queue.Count > 0 && (immediate || !_queueHeld) && ComposerReady && !_lifetime.IsCancellationRequested;
        Trace.WriteLine($"PersonaBotView.ContinueQueueAfterRun: waiting={_queue.Count}, held={_queueHeld}, immediate={immediate}, go={go}");
        RefreshQueueStrip();
        if (go)
        {
            Dispatcher.UIThread.Post(async () => await RunNextQueuedAsync());
        }
    }

    private async Task RunNextQueuedAsync()
    {
        Trace.WriteLine("PersonaBotView.RunNextQueuedAsync enter");
        if (_run != null || !ComposerReady || _pausePending || !_queue.TryDequeue(out var item) || item == null)
        {
            Trace.WriteLine("PersonaBotView.RunNextQueuedAsync exit: nothing started");
            return;
        }
        await StartRunAsync(item.Text, item.Image, item.Files);
        Trace.WriteLine("PersonaBotView.RunNextQueuedAsync exit");
    }

    /// <summary>Copies the waiting messages into a chat or session being saved.</summary>
    private void CaptureQueue(SessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.Queue = _queue.Snapshot().ToList();
        Trace.WriteLine($"PersonaBotView.CaptureQueue: {state.Queue.Count} waiting captured");
    }

    /// <summary>Loads a saved chat's queue, held: reopened messages never start on their own.</summary>
    private void RestoreQueue(SessionState? state)
    {
        _queue.Replace(state?.Queue);
        _queueHeld = _queue.Count > 0;
        Trace.WriteLine($"PersonaBotView.RestoreQueue: {_queue.Count} waiting, held={_queueHeld}");
        RefreshQueueStrip();
    }

    private void SaveQueueQuietly()
    {
        // Mid-run the chat history is being written on the AI's thread; the run saves the chat
        // (queue included) when it ends.
        if (_run != null)
        {
            Trace.WriteLine("PersonaBotView.SaveQueueQuietly: a run is active; it saves the queue when it ends");
            return;
        }
        Trace.WriteLine($"PersonaBotView.SaveQueueQuietly enter: {_queue.Count} waiting");
        try
        {
            SaveCurrentChat();
            Trace.WriteLine("PersonaBotView.SaveQueueQuietly exit: saved");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"PersonaBotView.SaveQueueQuietly exit: chat could not be saved: {ex.Message}");
            SetStatus(Loc.Format("Chat could not be saved: {0}", ex.Message));
        }
    }
}
