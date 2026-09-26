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

    /// <summary>Take a room snapshot now, without waiting for the interval.</summary>
    private const Keys LookNowKey = Keys.F3;

    /// <summary>Live voice on and off: talk hands-free, and talk over the Director to interrupt.</summary>
    private const Keys LiveKey = Keys.F4;

    /// <summary>What the mouse and keyboard currently mean.</summary>
    private enum SceneFocus
    {
        /// <summary>The application. Cursor visible, keys reach the composer, panels move.</summary>
        Interface,

        /// <summary>The room. Cursor hidden and pinned, WASD walks, the mouse looks.</summary>
        Fly
    }

    private SceneFocus _sceneFocus = SceneFocus.Interface;

    /// <summary>
    /// Set for the first frame after entering walking mode, so the pointer jump made by
    /// pinning it to the centre of the window is not read as an enormous mouse movement
    /// and does not spin the view on the way in.
    /// </summary>
    private bool _swallowNextLook;

    /// <summary>The panel under the crosshair while walking, for the crosshair's label.</summary>
    private string? _hoveredPanelName;

    /// <summary>Seconds in the last frame, so walking speed does not depend on the frame rate.</summary>
    private float _frameSeconds;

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
    private Rectangle _liveButtonBounds;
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
        // Nothing at all while another window has the focus.
        //
        // Walking mode hides the pointer and drags it back to the centre of this window
        // every frame, which does not stop being true when the user alt-tabs away - the
        // cursor is then yanked out of whatever they switched to, several times a second,
        // by a window they are no longer looking at. Leaving walking mode on the way out
        // gives the pointer back; returning to it is a click away, which is how it was
        // entered in the first place.
        if (!IsActive)
        {
            if (_sceneFocus == SceneFocus.Fly)
            {
                LeaveFlyMode("the window lost focus");
            }

            // The keyboard is deliberately not sampled either: a key held down while the
            // user alt-tabbed would otherwise read as pressed here for as long as they
            // held it somewhere else. Clearing the remembered state means the first frame
            // back sees a fresh press rather than a phantom release.
            _previousKeyboard = default;
            _previousMouse = Mouse.GetState();
            return;
        }

        var keyboard = Keyboard.GetState();
        var mouse = Mouse.GetState();

        // The settings overlay is a form. Walking around behind it with the pointer
        // hidden would leave the user typing a shared key they cannot see the cursor in.
        if (_settingsOpen && _sceneFocus == SceneFocus.Fly)
        {
            LeaveFlyMode("the settings screen opened");
        }

        if (_sceneFocus == SceneFocus.Fly)
        {
            UpdateFly(keyboard, mouse);

            // Deliberately nothing else. Walking mode owns the whole keyboard: W and S
            // reaching the composer while the user paces around the room is exactly the
            // confusion the two modes exist to prevent.
            _previousKeyboard = keyboard;

            // The pointer was re-centred inside UpdateFly, so the state captured at the
            // top of this method is already stale and must not become the baseline for
            // the next frame's delta.
            _previousMouse = Mouse.GetState();
            return;
        }

        UpdatePanelControls(keyboard, mouse);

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

    /// <summary>
    /// Walking mode: the mouse turns the view and WASD moves it.
    ///
    /// The pointer is hidden and put back in the middle of the window every frame, which
    /// is how a first-person view gets movement that never runs out of desk and never
    /// leaves the window. The cost is that the pointer's absolute position is meaningless
    /// while this runs, so a click here is aimed with the crosshair instead.
    /// </summary>
    private void UpdateFly(KeyboardState keyboard, MouseState mouse)
    {
        var scene = _spatialScene;
        if (scene == null)
        {
            AutomatonDebug.LogError("DirectorGame.UpdateFly: there is no scene to walk around");
            LeaveFlyMode("the scene is not ready");
            return;
        }

        var viewport = GraphicsDevice.Viewport;
        var centre = new Point(viewport.Width / 2, viewport.Height / 2);

        if (_swallowNextLook)
        {
            _swallowNextLook = false;
        }
        else
        {
            scene.Camera.Look(mouse.X - centre.X, mouse.Y - centre.Y, _settings.MouseLookSensitivity);
        }

        Mouse.SetPosition(centre.X, centre.Y);

        var running = keyboard.IsKeyDown(Keys.LeftShift) || keyboard.IsKeyDown(Keys.RightShift);
        var forward = Axis(keyboard, Keys.W, Keys.S);
        var right = Axis(keyboard, Keys.D, Keys.A);
        var up = Axis(keyboard, Keys.E, Keys.Q);
        scene.Camera.Walk(forward, right, up, _frameSeconds, running);

        scene.Camera.Dolly(mouse.ScrollWheelValue - _previousMouse.ScrollWheelValue);

        // What the crosshair is on, so the overlay can say so and a click knows what it hit.
        var aimed = scene.TryPick(centre, viewport, out var panel, out _);
        _hoveredPanelName = aimed && panel != null ? panel.Name : null;

        if (WasPressed(keyboard, Keys.Escape))
        {
            LeaveFlyMode("Escape");
            return;
        }

        if (mouse.LeftButton == ButtonState.Pressed && _previousMouse.LeftButton == ButtonState.Released && aimed)
        {
            // Clicking a panel is how you sit back down at it. Clicking nothing keeps
            // walking, so a stray click at the ceiling does not eject the user.
            LeaveFlyMode($"the {_hoveredPanelName} panel was clicked");
        }
    }

    /// <summary>+1 for the positive key, -1 for the negative one, 0 for both or neither.</summary>
    private static float Axis(KeyboardState keyboard, Keys positive, Keys negative)
    {
        var value = 0f;
        if (keyboard.IsKeyDown(positive))
        {
            value += 1f;
        }

        if (keyboard.IsKeyDown(negative))
        {
            value -= 1f;
        }

        return value;
    }

    private void EnterFlyMode(string trigger)
    {
        if (_sceneFocus == SceneFocus.Fly)
        {
            return;
        }

        AutomatonDebug.LogInfo($"DirectorGame.EnterFlyMode: Entry - trigger={trigger}");

        _sceneFocus = SceneFocus.Fly;
        _swallowNextLook = true;
        _hoveredPanelName = null;
        IsMouseVisible = false;

        // A countdown that fires while nobody is looking at the composer would send a
        // half-finished message at the Director from behind the user's back.
        _autoSend.Cancel();

        // Buttons held when the user walked off must not still be held when they return.
        _talkButtonHeld = false;
        _clearButtonHeld = false;
        _sendButtonHeld = false;

        AutomatonDebug.LogInfo("DirectorGame.EnterFlyMode: Exit");
    }

    private void LeaveFlyMode(string trigger)
    {
        if (_sceneFocus == SceneFocus.Interface)
        {
            return;
        }

        AutomatonDebug.LogInfo($"DirectorGame.LeaveFlyMode: Entry - trigger={trigger}");

        _sceneFocus = SceneFocus.Interface;
        _hoveredPanelName = null;
        IsMouseVisible = true;
        TouchAutoSend();

        AutomatonDebug.LogInfo("DirectorGame.LeaveFlyMode: Exit");
    }

    private void UpdateKeyboard(KeyboardState keyboard)
    {
        var control = keyboard.IsKeyDown(Keys.LeftControl) || keyboard.IsKeyDown(Keys.RightControl);
        var shift = keyboard.IsKeyDown(Keys.LeftShift) || keyboard.IsKeyDown(Keys.RightShift);

        if (control && WasPressed(keyboard, Keys.R))
        {
            _spatialScene?.ResetScene();
        }

        if (WasPressed(keyboard, LookNowKey))
        {
            CaptureRoomFrame("the look-now key");
        }

        if (WasPressed(keyboard, LiveKey))
        {
            ToggleLive("the live key");
        }

        // Push-to-talk is a hold, so it is edge-detected in both directions. Pressing it while
        // live voice runs is a wish to go back to push-to-talk.
        if (WasPressed(keyboard, PushToTalkKey) && _live?.IsOn == true)
        {
            _live.Stop("You pressed the talk key.");
        }
        else if (WasPressed(keyboard, PushToTalkKey))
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

        ScenePanel? hitPanel = null;
        var hitPoint = new Point(-1, -1);
        if (_spatialScene != null &&
            _spatialScene.TryPick(screenPosition, GraphicsDevice.Viewport, out var picked, out var pickedPoint))
        {
            hitPanel = picked;
            hitPoint = pickedPoint;
        }

        // Only the conversation surface has controls on it, so only its pixels are worth
        // handing to the hit tests below. Everything else is a miss as far as they know.
        var position = ReferenceEquals(hitPanel, _spatialScene?.Conversation)
            ? hitPoint
            : new Point(-1, -1);

        var pressedNow = mouse.LeftButton == ButtonState.Pressed &&
                         _previousMouse.LeftButton == ButtonState.Released;
        var releasedNow = mouse.LeftButton == ButtonState.Released;

        if (pressedNow)
        {
            if (hitPanel == null)
            {
                // Clicking away from every panel is how you get up and walk around. It is
                // the gesture the user asked for and it needs no key to discover.
                EnterFlyMode("a click landed on empty scene");
                return;
            }

            if (ReferenceEquals(hitPanel, _spatialScene?.Room))
            {
                // The room panel is one big button: it has nothing on it to press except
                // the picture, and what you want from a stale picture is a fresh one.
                CaptureRoomFrame("the room panel was clicked");
                return;
            }
        }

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

        if (WasClicked(mouse, _liveButtonBounds))
        {
            ToggleLive("the live button");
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

    /// <summary>
    /// Moving and turning a panel with the pointer, in interface mode.
    ///
    /// Whichever panel is under the pointer is the one that moves, falling back to the
    /// conversation panel when the pointer is over empty scene. Falling back rather than
    /// doing nothing keeps the gesture that existed when there was only one panel working
    /// exactly as it did - a right-drag anywhere still moves the conversation.
    /// </summary>
    private void UpdatePanelControls(KeyboardState keyboard, MouseState mouse)
    {
        var scene = _spatialScene;
        if (scene == null)
        {
            return;
        }

        var dragging = (mouse.RightButton == ButtonState.Pressed && _previousMouse.RightButton == ButtonState.Pressed) ||
                       (mouse.MiddleButton == ButtonState.Pressed && _previousMouse.MiddleButton == ButtonState.Pressed);

        var shift = keyboard.IsKeyDown(Keys.LeftShift) || keyboard.IsKeyDown(Keys.RightShift);
        var control = keyboard.IsKeyDown(Keys.LeftControl) || keyboard.IsKeyDown(Keys.RightControl);
        var wheelDelta = mouse.ScrollWheelValue - _previousMouse.ScrollWheelValue;

        if (!dragging && wheelDelta == 0)
        {
            return;
        }

        var panel = ResolveManipulatedPanel(scene, mouse);
        if (panel == null)
        {
            return;
        }

        if (mouse.RightButton == ButtonState.Pressed && _previousMouse.RightButton == ButtonState.Pressed)
        {
            panel.Move(mouse.X - _previousMouse.X, mouse.Y - _previousMouse.Y, GraphicsDevice.Viewport);
        }

        if (mouse.MiddleButton == ButtonState.Pressed && _previousMouse.MiddleButton == ButtonState.Pressed)
        {
            SpatialSceneRenderer.RotateFromDrag(panel, mouse.X - _previousMouse.X);
        }

        if (control && wheelDelta != 0)
        {
            // Ctrl wins when both modifiers are held: yaw is easier to identify visually
            // than a small depth change, and the wheel must perform exactly one action.
            SpatialSceneRenderer.RotateFromWheel(panel, wheelDelta);
        }
        else if (shift && wheelDelta != 0)
        {
            panel.ChangeDepth(wheelDelta);
        }
    }

    /// <summary>
    /// The panel a pointer gesture applies to: the one under the pointer, or the
    /// conversation when the pointer is over nothing.
    ///
    /// Resolved fresh on every gesture rather than latched on button-down. A drag that
    /// crosses off the panel it started on keeps moving that panel anyway, because the
    /// panel travels with the pointer and the pointer is therefore never off it.
    /// </summary>
    private ScenePanel? ResolveManipulatedPanel(SpatialSceneRenderer scene, MouseState mouse)
    {
        if (scene == null)
        {
            AutomatonDebug.LogError("DirectorGame.ResolveManipulatedPanel: scene is null");
            return null;
        }

        if (scene.TryPick(new Point(mouse.X, mouse.Y), GraphicsDevice.Viewport, out var panel, out _) && panel != null)
        {
            return panel;
        }

        return scene.Conversation;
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

        // Walking mode owns the keyboard, and this is the one path that does not go
        // through UpdateInput to be told so: it is a window event raised by the OS, not
        // something the loop polls. Without this, walking across the room types
        // "wasssdaswwsa" into the composer - and with auto-send armed, sends it to the
        // Director.
        if (_sceneFocus == SceneFocus.Fly)
        {
            return;
        }

        // Nor while another window has the focus. MonoGame's DesktopGL backend can deliver
        // a character that arrived as the window was losing focus, and it must not land in
        // a message the user is composing somewhere else.
        if (!IsActive)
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

    /// <summary>Live voice on or off. Starting takes the microphone from push-to-talk and the wake phrase.</summary>
    private void ToggleLive(string trigger)
    {
        AutomatonDebug.LogInfo($"DirectorGame.ToggleLive: Entry - {trigger}, on={_live?.IsOn}");
        if (_live == null)
        {
            return;
        }

        if (_live.IsOn)
        {
            _live.Stop("You switched live voice off.");
            return;
        }

        if (!_attached)
        {
            AddProblem("Not attached to a Director, so live voice cannot start.");
            return;
        }

        if (_isRecording)
        {
            EndRecording(cancelled: true);
        }

        _wake?.Stop();
        _audio?.StopPlayback();
        _liveLine = "Starting live voice…";
        _ = _live.StartAsync();
        AutomatonDebug.LogInfo("DirectorGame.ToggleLive: Exit - starting");
    }

    private void OnLiveChanged(bool on, string message)
    {
        AutomatonDebug.LogInfo($"DirectorGame.OnLiveChanged: on={on} - {message}");
        _liveLine = on ? "Listening" : string.Empty;
        AddSystem(on ? $"Live voice on - just talk, and talk over the Director to interrupt. {LiveKey} ends it." : message);
        if (!on)
        {
            StartWakeIfEligible();
        }
    }

    /// <summary>The configured recording device's name, for live voice to open the same one; null for the default.</summary>
    private string? InputDeviceName()
    {
        var index = _settings.InputDeviceIndex;
        if (index == WindowsDirectorSettings.SystemDefaultInputDevice)
        {
            return null;
        }

        return WindowsDirectorAudio.DescribeInputDevices().FirstOrDefault(device => device.Index == index).Name;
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

        if (_live?.IsOn == true)
        {
            // Live voice holds the microphone and hears everything anyway.
            AutomatonDebug.Log("DirectorGame.StartWakeIfEligible: not arming, live voice is on");
            _wake?.Stop();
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
