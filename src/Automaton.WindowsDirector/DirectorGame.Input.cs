using Automaton.Core.Services;
using Automaton.Core.Voice;
using Automaton.WindowsDirector.Rendering;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace Automaton.WindowsDirector;

/// <summary>
/// Keyboard, mouse, the talk button, and the microphone ownership rule.
/// </summary>
public sealed partial class DirectorGame
{
    /// <summary>Hold to talk, as the phone's talk button is held.</summary>
    private const Keys PushToTalkKey = Keys.F2;

    private KeyboardState _previousKeyboard;
    private MouseState _previousMouse;

    /// <summary>Scroll offset of the transcript, in pixels from the top of the content.</summary>
    private float _scrollOffset;

    /// <summary>
    /// True while the view should follow new lines. Cleared when the user scrolls up, so
    /// reading back through the conversation is not yanked away by an arriving reply.
    /// </summary>
    private bool _stickToBottom = true;

    private float _transcriptContentHeight;
    private Rectangle _transcriptBounds;
    private Rectangle _autoSendButtonBounds;
    private Rectangle _targetButtonBounds;

    /// <summary>
    /// The round controls, positioned by the draw pass.
    ///
    /// Layout lives with drawing rather than being computed twice, so the circle the user
    /// sees and the circle that is hit-tested cannot drift apart.
    /// </summary>
    private NeonCircleButton _talkButton;
    private NeonCircleButton _clearButton;
    private NeonCircleButton _sendButton;

    private bool _talkButtonHeld;
    private bool _clearButtonHeld;
    private bool _sendButtonHeld;

    /// <summary>When the press ring started, or negative when none is running.</summary>
    private double _rippleStartMs = -1;

    private void UpdateInput()
    {
        var keyboard = Keyboard.GetState();
        var mouse = Mouse.GetState();

        UpdateSpatialControls(keyboard, mouse);

        // The overlay is modal and takes every key. Letting the conversation keep its key
        // handling underneath would mean Enter sent the composed message while the user
        // was tabbing between settings rows.
        if (_settingsOpen)
        {
            UpdateSettingsKeyboard(keyboard);
        }
        else
        {
            UpdateKeyboard(keyboard);
            UpdateMouse(mouse);
        }

        // Available from both, so there is always a way back out.
        if (WasPressed(keyboard, Keys.F10) && !_settingsOpen)
        {
            ToggleSettings();
        }

        _previousKeyboard = keyboard;
        _previousMouse = mouse;
    }

    private void UpdateKeyboard(KeyboardState keyboard)
    {
        var control = keyboard.IsKeyDown(Keys.LeftControl) || keyboard.IsKeyDown(Keys.RightControl);
        var shift = keyboard.IsKeyDown(Keys.LeftShift) || keyboard.IsKeyDown(Keys.RightShift);

        if (control && WasPressed(keyboard, Keys.R))
        {
            _spatialScene?.ResetPanel();
        }

        // Push-to-talk is a hold, so it is edge-detected in both directions.
        if (WasPressed(keyboard, PushToTalkKey))
        {
            BeginRecording(fromWake: false);
        }
        else if (WasReleased(keyboard, PushToTalkKey) && _isRecording && !_recordingFromWake)
        {
            EndRecording(cancelled: false);
        }

        if (WasPressed(keyboard, Keys.Enter))
        {
            if (shift)
            {
                _composer.InsertNewLine();
            }
            else
            {
                Send("the send key");
            }
        }

        if (WasPressed(keyboard, Keys.Escape))
        {
            // Escape means "stop": it abandons a recording if one is running, and clears
            // the composed message otherwise.
            if (_isRecording)
            {
                EndRecording(cancelled: true);
            }
            else
            {
                _composer.Clear();
                TouchAutoSend();
            }
        }

        if (WasPressed(keyboard, Keys.Back))
        {
            if (control)
            {
                _composer.BackspaceWord();
            }
            else
            {
                _composer.Backspace();
            }

            TouchAutoSend();
        }

        if (WasPressed(keyboard, Keys.Delete))
        {
            _composer.Delete();
            TouchAutoSend();
        }

        if (WasPressed(keyboard, Keys.Left))
        {
            _composer.MoveLeft();
        }

        if (WasPressed(keyboard, Keys.Right))
        {
            _composer.MoveRight();
        }

        if (WasPressed(keyboard, Keys.Home))
        {
            _composer.MoveToStart();
        }

        if (WasPressed(keyboard, Keys.End))
        {
            _composer.MoveToEnd();
        }

        if (WasPressed(keyboard, Keys.Tab))
        {
            CycleTarget();
        }
    }

    private void UpdateMouse(MouseState mouse)
    {
        var screenPosition = new Point(mouse.X, mouse.Y);
        var position = _spatialScene != null &&
                       _spatialScene.TryMapScreenToPanel(screenPosition, GraphicsDevice.Viewport, out var mapped)
            ? mapped
            : new Point(-1, -1);

        var pressedNow = mouse.LeftButton == ButtonState.Pressed &&
                         _previousMouse.LeftButton == ButtonState.Released;
        var releasedNow = mouse.LeftButton == ButtonState.Released;

        // The talk button is a hold, like the key, so press and release are separate.
        if (pressedNow && _talkButton.Contains(position))
        {
            _talkButtonHeld = true;
            BeginRecording(fromWake: false);
        }
        else if (releasedNow && _talkButtonHeld)
        {
            _talkButtonHeld = false;

            if (_isRecording && !_recordingFromWake)
            {
                EndRecording(cancelled: false);
            }
        }

        // Clear and Send act on release rather than on press, so a press that lands on the
        // wrong circle can be taken back by moving off it before letting go - which for
        // Send is the difference between a stray click and a message the Director acts on.
        if (pressedNow && _clearButton.Contains(position))
        {
            _clearButtonHeld = true;
        }
        else if (releasedNow && _clearButtonHeld)
        {
            _clearButtonHeld = false;

            if (_clearButton.Contains(position))
            {
                _composer.Clear();
                TouchAutoSend();
            }
        }

        if (pressedNow && _sendButton.Contains(position))
        {
            _sendButtonHeld = true;
        }
        else if (releasedNow && _sendButtonHeld)
        {
            _sendButtonHeld = false;

            if (_sendButton.Contains(position))
            {
                Send("the send button");
            }
        }

        if (WasClicked(mouse, _autoSendButtonBounds))
        {
            ToggleAutoSend();
        }

        if (WasClicked(mouse, _targetButtonBounds))
        {
            CycleTarget();
        }

        if (WasClicked(mouse, _settingsButtonBounds))
        {
            ToggleSettings();
        }

        UpdateScrolling(mouse, position);
    }

    private void UpdateScrolling(MouseState mouse, Point position)
    {
        var keyboard = Keyboard.GetState();
        var shift = keyboard.IsKeyDown(Keys.LeftShift) || keyboard.IsKeyDown(Keys.RightShift);
        var control = keyboard.IsKeyDown(Keys.LeftControl) || keyboard.IsKeyDown(Keys.RightControl);
        if (shift || control)
        {
            return;
        }

        var wheelDelta = mouse.ScrollWheelValue - _previousMouse.ScrollWheelValue;
        if (wheelDelta == 0 || !_transcriptBounds.Contains(position))
        {
            return;
        }

        // One wheel notch is 120 units; a line is roughly the body line height.
        var lineHeight = _renderer?.Body.LineHeight ?? 16f;
        _scrollOffset -= wheelDelta / 120f * lineHeight * 3f;

        var maximumScroll = Math.Max(0f, _transcriptContentHeight - _transcriptBounds.Height);
        _scrollOffset = Math.Clamp(_scrollOffset, 0f, maximumScroll);

        // Scrolling to the very bottom is how the user asks to follow along again.
        _stickToBottom = _scrollOffset >= maximumScroll - 1f;
    }

    private bool WasPressed(KeyboardState keyboard, Keys key) =>
        keyboard.IsKeyDown(key) && _previousKeyboard.IsKeyUp(key);

    private bool WasReleased(KeyboardState keyboard, Keys key) =>
        keyboard.IsKeyUp(key) && _previousKeyboard.IsKeyDown(key);

    private bool WasClicked(MouseState mouse, Rectangle bounds) =>
        mouse.LeftButton == ButtonState.Pressed &&
        _previousMouse.LeftButton == ButtonState.Released &&
        _spatialScene != null &&
        _spatialScene.TryMapScreenToPanel(new Point(mouse.X, mouse.Y), GraphicsDevice.Viewport, out var panelPoint) &&
        bounds.Contains(panelPoint);

    private void UpdateSpatialControls(KeyboardState keyboard, MouseState mouse)
    {
        var scene = _spatialScene;
        if (scene == null)
        {
            return;
        }

        if (mouse.RightButton == ButtonState.Pressed && _previousMouse.RightButton == ButtonState.Pressed)
        {
            scene.MovePanel(mouse.X - _previousMouse.X, mouse.Y - _previousMouse.Y, GraphicsDevice.Viewport);
        }

        if (mouse.MiddleButton == ButtonState.Pressed && _previousMouse.MiddleButton == ButtonState.Pressed)
        {
            scene.RotatePanelFromDrag(mouse.X - _previousMouse.X);
        }

        var shift = keyboard.IsKeyDown(Keys.LeftShift) || keyboard.IsKeyDown(Keys.RightShift);
        var control = keyboard.IsKeyDown(Keys.LeftControl) || keyboard.IsKeyDown(Keys.RightControl);
        var wheelDelta = mouse.ScrollWheelValue - _previousMouse.ScrollWheelValue;
        if (control && wheelDelta != 0)
        {
            // Ctrl wins when both modifiers are held: yaw is easier to identify visually
            // than a small depth change, and the wheel must perform exactly one action.
            scene.RotatePanelFromWheel(wheelDelta);
        }
        else if (shift && wheelDelta != 0)
        {
            scene.ChangePanelDepth(wheelDelta);
        }
    }

    /// <summary>Typed characters arrive already translated by the OS, accents and all.</summary>
    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        // Enter, backspace and tab are handled as keys above; letting them through here
        // as well would insert a literal control character and act twice.
        if (char.IsControl(e.Character))
        {
            return;
        }

        if (_settingsOpen)
        {
            _settingsScreen?.Type(e.Character);
            return;
        }

        _composer.Insert(e.Character);
        TouchAutoSend();
    }

    // ------------------------------------------------------------------- the actions

    private void Send(string trigger)
    {
        AutomatonDebug.LogInfo($"DirectorGame.Send: Entry - trigger={trigger}");

        if (_session == null)
        {
            AutomatonDebug.LogError("DirectorGame.Send: Exit - no session");
            return;
        }

        if (_composer.IsEmpty)
        {
            AutomatonDebug.LogInfo("DirectorGame.Send: Exit - nothing composed");
            return;
        }

        if (!_attached)
        {
            AddProblem("Not attached to a Director, so that was not sent.");
            AutomatonDebug.LogWarning("DirectorGame.Send: Exit - not attached");
            return;
        }

        // Taken before the await, so a keystroke landing mid-send cannot send twice.
        var text = _composer.Take();
        Add(TranscriptEntry.Create(TranscriptSpeaker.You, text));
        TouchAutoSend();

        _ = SendAsync(text);

        AutomatonDebug.LogInfo($"DirectorGame.Send: Exit - {text.Length} char(s)");
    }

    private async Task SendAsync(string text)
    {
        try
        {
            var sent = await _session!.SendAsync(text);
            if (!sent)
            {
                Post(() => AddProblem("That message could not be sent."));
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorGame.SendAsync: {ex.GetType().Name}: {ex.Message}");
            Post(() => AddProblem($"That message could not be sent: {ex.Message}"));
        }
    }

    private void ToggleAutoSend()
    {
        _settings.AutoSendEnabled = !_settings.AutoSendEnabled;
        AutomatonDebug.LogInfo($"DirectorGame.ToggleAutoSend: now {_settings.AutoSendEnabled}");

        AddSystem(_settings.AutoSendEnabled
            ? $"Auto-send on. A pause of {DirectorAutoSendFormat(_settings.AutoSendPauseMs)} sends the message."
            : "Auto-send off.");

        TouchAutoSend();
    }

    private static string DirectorAutoSendFormat(int milliseconds) =>
        Core.Director.DirectorAutoSend.FormatSeconds(milliseconds);

    /// <summary>
    /// Moves to the next device that can host a Director. The session does the detach and
    /// re-attach; this only chooses.
    /// </summary>
    private void CycleTarget()
    {
        if (_session == null || _hosts.Count == 0)
        {
            AutomatonDebug.LogInfo("DirectorGame.CycleTarget: no hosts to choose between");
            return;
        }

        var current = _session.TargetDeviceId;
        var index = -1;
        for (var candidate = 0; candidate < _hosts.Count; candidate++)
        {
            if (string.Equals(_hosts[candidate].DeviceId, current, StringComparison.Ordinal))
            {
                index = candidate;
                break;
            }
        }

        var next = _hosts[(index + 1) % _hosts.Count];
        AutomatonDebug.LogInfo($"DirectorGame.CycleTarget: switching to {next.DeviceName}");

        _session.TargetDeviceId = next.DeviceId;
        AddSystem($"Talking to {next.DeviceName}.");
    }

    // ------------------------------------------------------ recording, and the mic rule

    /// <summary>
    /// Opens the microphone.
    ///
    /// <b>The mic ownership rule.</b> The wake recognizer and NAudio capture both want the
    /// one input device and neither shares it, so the recognizer is stopped - which
    /// genuinely releases the device, see <see cref="WindowsWakePhraseActivation.Stop"/> -
    /// before capture starts. It is rearmed in <see cref="RearmWakeAfterPlaybackAsync"/>,
    /// after the reply has finished speaking, never before.
    /// </summary>
    private void BeginRecording(bool fromWake)
    {
        AutomatonDebug.LogInfo($"DirectorGame.BeginRecording: Entry - fromWake={fromWake}");

        if (_audio == null)
        {
            AutomatonDebug.LogError("DirectorGame.BeginRecording: Exit - no audio");
            return;
        }

        if (_isRecording)
        {
            AutomatonDebug.LogInfo("DirectorGame.BeginRecording: Exit - already recording");
            return;
        }

        // The user has started talking, so whatever is being said back is no longer what
        // they are waiting for.
        _audio.StopPlayback();
        _wake?.Stop();

        // Only a wake-started recording ends itself; a held key or button ends when it is
        // released, and arming an endpoint detector as well would cut the user off.
        var started = fromWake
            ? _audio.StartCapture(new VoiceUtteranceEndpointOptions(), OnAutomaticCaptureEndpoint)
            : _audio.StartCapture();

        if (!started)
        {
            AddProblem("The microphone could not be opened. Check the input device in settings.");
            StartWakeIfEligible();
            AutomatonDebug.LogError("DirectorGame.BeginRecording: Exit - capture refused");
            return;
        }

        _isRecording = true;
        _recordingFromWake = fromWake;
        _dictationHint = fromWake ? "Listening…" : "Listening — release to send.";

        // Started here rather than on the click, so the ring only runs for a press that was
        // actually accepted. A ripple on a refused press says the wrong thing.
        _rippleStartMs = _elapsedMs;

        TouchAutoSend();

        AutomatonDebug.LogInfo("DirectorGame.BeginRecording: Exit - recording");
    }

    /// <summary>The shared endpoint detector decided the request was finished.</summary>
    private void OnAutomaticCaptureEndpoint(VoiceUtteranceEndReason reason)
    {
        AutomatonDebug.LogInfo($"DirectorGame.OnAutomaticCaptureEndpoint: {reason}");

        // Raised off a capture thread, so it crosses onto the loop like everything else.
        Post(() => EndRecording(cancelled: reason == VoiceUtteranceEndReason.NoSpeech));
    }

    private void EndRecording(bool cancelled)
    {
        AutomatonDebug.LogInfo($"DirectorGame.EndRecording: Entry - cancelled={cancelled}");

        if (!_isRecording)
        {
            AutomatonDebug.LogInfo("DirectorGame.EndRecording: Exit - was not recording");
            return;
        }

        _isRecording = false;
        _recordingFromWake = false;
        _dictationHint = cancelled ? string.Empty : "Transcribing…";
        TouchAutoSend();

        _ = FinishRecordingAsync(cancelled);

        AutomatonDebug.LogInfo("DirectorGame.EndRecording: Exit");
    }

    private async Task FinishRecordingAsync(bool cancelled)
    {
        try
        {
            if (_audio == null)
            {
                return;
            }

            if (cancelled)
            {
                await _audio.CancelCaptureAsync();
                return;
            }

            var durationMs = _audio.CapturedMilliseconds;
            var wav = await _audio.StopCaptureAsync();

            if (wav == null)
            {
                Post(() =>
                {
                    _dictationHint = string.Empty;
                    AddSystem("That was too short to send.");
                    TouchAutoSend();
                });
                return;
            }

            if (_session == null)
            {
                return;
            }

            await _session.DictateAsync(wav, durationMs);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorGame.FinishRecordingAsync: {ex.GetType().Name}: {ex.Message}");
            Post(() => AddProblem($"That recording could not be sent: {ex.Message}"));
        }
        finally
        {
            // Whatever happened to the clip, the microphone is free again.
            Post(StartWakeIfEligible);
        }
    }

    // ------------------------------------------------------------------ wake activation

    /// <summary>
    /// Starts wake listening when it is turned on and nothing else owns the microphone.
    /// Every reason not to arm it is decided here rather than at the call sites.
    /// </summary>
    private void StartWakeIfEligible()
    {
        if (!_settings.WakeWordEnabled)
        {
            _wake?.Stop();
            _wakeState = VoiceActivationState.Stopped;
            _wakeDetail = string.Empty;
            return;
        }

        if (_isRecording)
        {
            AutomatonDebug.Log("DirectorGame.StartWakeIfEligible: not arming, a recording is running");
            return;
        }

        if (_audio?.IsPlaying == true)
        {
            AutomatonDebug.Log("DirectorGame.StartWakeIfEligible: not arming, a reply is still playing");
            return;
        }

        if (_wake == null)
        {
            _wake = new WindowsWakePhraseActivation(_settings.WakePhrase);
            _wake.StateChanged += (state, detail) => Post(() =>
            {
                _wakeState = state;
                _wakeDetail = detail ?? string.Empty;

                if (state is VoiceActivationState.Unavailable or VoiceActivationState.Error &&
                    !string.IsNullOrWhiteSpace(detail))
                {
                    AddProblem(detail);
                }
            });

            _wake.Activated += detection => Post(() => OnWakePhraseDetected(detection));
        }
        else
        {
            // The phrase can have been changed in settings since the last arm.
            _wake.ConfigureWakePhrase(_settings.WakePhrase);
        }

        if (!_wake.IsRunning)
        {
            _wake.Start();
        }
    }

    private void OnWakePhraseDetected(WakePhraseDetection detection)
    {
        AutomatonDebug.LogInfo($"DirectorGame.OnWakePhraseDetected: '{detection.Transcript}'");

        // Anything the user said after the phrase in the same breath was heard by the
        // wake grammar, not transcribed properly, so it seeds the message and the rest is
        // captured and sent to the host to transcribe.
        if (!string.IsNullOrWhiteSpace(detection.Remainder))
        {
            _composer.AppendDictation(detection.Remainder);
        }

        BeginRecording(fromWake: true);
    }

    /// <summary>
    /// Rearms wake listening once the reply has finished speaking.
    ///
    /// The wait is the point: rearming while the speakers are still going means the
    /// microphone hears the reply, and a Director that wakes itself up is a loop.
    /// </summary>
    private async Task RearmWakeAfterPlaybackAsync()
    {
        try
        {
            if (!_settings.WakeWordEnabled || _audio == null)
            {
                return;
            }

            while (_audio.IsPlaying)
            {
                await Task.Delay(100);
            }

            await Task.Delay(WakeRearmDelayMs);
            Post(StartWakeIfEligible);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorGame.RearmWakeAfterPlaybackAsync: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
