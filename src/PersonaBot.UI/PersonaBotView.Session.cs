namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private readonly List<TranscriptEntry> _entries = [];
    private SessionState? _savedSession;
    private bool _transcriptRestored;
    private Task? _bootTask;
    private TaskCompletionSource? _runFinished;

    private SessionState? LoadVmSession() => _machineTabs
        ? SessionStore.LoadFor(_chatStore ?? throw new InvalidOperationException("The machine's chat store isn't ready."))
        : SessionStore.Load();

    private void SaveVmSession(SessionState state)
    {
        if (_machineTabs) SessionStore.SaveFor(_chatStore ?? throw new InvalidOperationException("The machine's chat store isn't ready."), state);
        else SessionStore.Save(state);
    }

    private async Task RestoreSessionAsync()
    {
        if (_preview || _savedSession == null || _chat == null) return;
        _chat.Restore(_savedSession, desktopRestarted: _vm?.Restored == false);
        UpdateContextRing(_chat.ContextUsage);
        if (!_transcriptRestored)
        {
            foreach (var entry in _savedSession.Transcript) AppendMessage(entry.Role, entry.Text, entry.Image, entry.Time);
            _transcriptRestored = true;
        }
        _prompt.Text = _savedSession.Draft;
        if (_savedSession.Attachment != null) SetAttachment(_savedSession.Attachment);
        RestoreQueue(_savedSession);
        if (_savedSession.FrozenFrame != null && _vm?.Restored == true)
        {
            _screen.SetFrame(_savedSession.FrozenFrame);
            await PauseDesktopAsync(freeze: true);
        }
        else if (_savedSession.AiPaused) await PauseDesktopAsync();
        if (_savedSession.Interrupted && string.IsNullOrWhiteSpace(_prompt.Text))
            _prompt.Text = "Continue the previous test from the restored desktop. Inspect the current screen first.";
    }

    private async Task SaveSessionAsync()
    {
        if (_preview || _chat == null || _vm == null) return;
        var wasFrozen = _frozen;
        var state = new SessionState
        {
            // Closing saves the chat and shuts the Linux desktop down, like closing any VM; the next start
            // boots it fresh. RAM snapshots (slow: the whole memory image) are taken on request instead,
            // from the snapshot manager.
            SnapshotTag = null, CpuCount = _vm.CpuCount, MemoryMb = _vm.MemoryMb,
            Draft = _prompt.Text ?? "", Attachment = _attachment,
            FrozenFrame = wasFrozen ? _screen.ExportAnnotatedPng() : null,
            Interrupted = _run != null, AiPaused = _pauseReady || _pausePending, Transcript = _entries.ToList()
        };
        if (_screen.HasAnnotations) state.Attachment = _screen.ExportAnnotatedPng();
        CaptureQueue(state);
        _frozen = true; _pendingHover = null;
        _run?.Cancel();
        if (_runFinished != null) await _runFinished.Task;
        await _manualInput.WaitAsync();
        try
        {
            // Capture only after the provider/tool loop and operator input have settled.
            _chat.Capture(state); state.Transcript = _entries.ToList();
            _chatStore?.Save(_chatStore.ActiveId, state);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            if (state.SnapshotTag == null)
            {
                SetStatus("Saving the chat and shutting down the Linux desktop…");
                SaveVmSession(state);
            }
            else
            {
                SetStatus("Saving the Linux desktop and chat. This can take a moment…");
                await _vm.Shell.SynchronizeAsync(timeout.Token);
                await _vm.SuspendAsync(state.SnapshotTag, timeout.Token);
                try { SaveVmSession(state); }
                catch { await _vm.ResumeAsync(); throw; }
            }
            var previous = _savedSession?.SnapshotTag;
            _savedSession = state;
            // Only a newer checkpoint replaces an older one. Closing without a checkpoint (the normal
            // case, PERSONAS.md §1) must not delete one the operator kept in the snapshot manager.
            if (previous != null && state.SnapshotTag != null && previous != state.SnapshotTag)
            {
                try { await _vm.DeleteCheckpointAsync(previous); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
            }
        }
        catch { _frozen = wasFrozen; throw; }
        finally { _manualInput.Release(); }
    }
}
