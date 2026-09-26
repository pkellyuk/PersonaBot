using Automaton.Core.Services;
using Automaton.Core.Director;
using Automaton.Core.Voice;
using Automaton.WindowsDirector.Rendering;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Automaton.WindowsDirector;

/// <summary>
/// Layout and drawing. Everything here reads state and draws it; nothing here decides
/// anything.
/// </summary>
public sealed partial class DirectorGame
{
    private const int Padding = 14;
    private const int HeaderHeight = 42;
    private const int StatusHeight = 30;
    private const int TargetRowHeight = 34;
    private const int ComposerHeight = 104;

    /// <summary>Tall enough for the talk button plus its halo and the status line beneath.</summary>
    private const int ControlRowHeight = 150;

    private const int ButtonHeight = 30;

    /// <summary>Height of the caption strip under the room picture: a heading and two lines.</summary>
    private const int RoomCaptionHeight = 74;

    /// <summary>Radius of the hold-to-talk button when there is room for it.</summary>
    private const float TalkButtonRadius = 52f;

    /// <summary>Space kept clear around the talk button so its halo is not clipped.</summary>
    private const float HaloMargin = 22f;

    /// <summary>How long the press ring takes to run outward, in milliseconds.</summary>
    private const double RippleDurationMs = 520;

    /// <summary>Gap between the speaker label and the timestamp beside it.</summary>
    private const int GutterGap = 12;

    /// <summary>Gap between the timestamp and the start of the text column.</summary>
    private const int GutterTrailing = 16;

    /// <summary>
    /// Width of the label gutter, measured rather than assumed.
    ///
    /// It was a constant, and the timestamp drew straight through the speaker label:
    /// the widest label is only known once the font has been rasterised, and guessing it
    /// is guessing at the metrics of whatever font the machine actually had installed.
    /// </summary>
    private float MeasureGutter(TextRenderer renderer)
    {
        if (_gutterWidth > 0f)
        {
            return _gutterWidth;
        }

        var widestLabel = 0f;
        foreach (var speaker in Enum.GetValues<TranscriptSpeaker>())
        {
            var label = new TranscriptEntry(speaker, string.Empty, DateTime.Now).Who;
            widestLabel = Math.Max(widestLabel, renderer.Body.MeasureWidth(label));
        }

        // Every timestamp is HH:mm:ss, so one measurement covers all of them.
        var timestampWidth = renderer.Body.MeasureWidth("00:00:00");

        _gutterWidth = widestLabel + GutterGap + timestampWidth + GutterTrailing;
        return _gutterWidth;
    }

    /// <summary>Cached because it depends only on the atlas, which is built once.</summary>
    private float _gutterWidth;

    protected override void Draw(GameTime gameTime)
    {
        var renderer = _renderer;
        var spatialScene = _spatialScene;
        var panelSurface = _panelSurface;
        if (renderer == null || spatialScene == null || panelSurface == null)
        {
            // LoadContent has not run yet. A cleared window is the honest thing to show.
            GraphicsDevice.Clear(Theme.Background);
            base.Draw(gameTime);
            return;
        }

        GraphicsDevice.SetRenderTarget(panelSurface);
        GraphicsDevice.Clear(Theme.Background);
        DrawConversationSurface(renderer, new Rectangle(0, 0, panelSurface.Width, panelSurface.Height));

        DrawRoomSurface(renderer);

        // Handed over rather than passed as arguments: the scene owns where its panels are,
        // and the game owns what is on them. Two textures set here beats a Draw signature
        // that grows a parameter every time the scene gains a surface.
        spatialScene.Conversation.Texture = panelSurface;
        spatialScene.Room.Texture = _roomSurface;

        GraphicsDevice.SetRenderTarget(null);
        GraphicsDevice.Clear(new Color(3, 7, 14));
        var avatarState = ResolveAvatarState();
        spatialScene.Draw(avatarState, _elapsedMs);

        DrawSpatialOverlay(renderer, GraphicsDevice.Viewport.Bounds, spatialScene, avatarState);

        base.Draw(gameTime);
    }

    private void DrawConversationSurface(TextRenderer renderer, Rectangle viewport)
    {

        renderer.Begin();
        try
        {
            var y = DrawHeader(renderer, viewport);
            y = DrawStatusStrip(renderer, viewport, y);
            y = DrawTargetRow(renderer, viewport, y);

            var controlsTop = viewport.Height - ControlRowHeight - ComposerHeight;
            DrawTranscript(renderer, new Rectangle(0, y, viewport.Width, Math.Max(0, controlsTop - y)));
            DrawComposer(renderer, new Rectangle(0, controlsTop, viewport.Width, ComposerHeight));
            DrawControlRow(renderer, new Rectangle(0, viewport.Height - ControlRowHeight, viewport.Width, ControlRowHeight));

            // Last, so it covers everything it is modal over.
            if (_settingsOpen)
            {
                DrawSettings(renderer, viewport);
            }
        }
        finally
        {
            renderer.End();
        }

    }

    /// <summary>
    /// Draws the room panel's own surface: the latest frame, letterboxed, with a caption
    /// strip under it.
    ///
    /// Letterboxed rather than stretched. A webcam is 16:9 and the panel is not, and a
    /// room squashed to fit would quietly misrepresent what the Director is looking at.
    /// </summary>
    private void DrawRoomSurface(TextRenderer renderer)
    {
        var surface = _roomSurface;
        if (surface == null)
        {
            AutomatonDebug.LogWarning("DirectorGame.DrawRoomSurface: the room surface is null");
            return;
        }

        GraphicsDevice.SetRenderTarget(surface);
        GraphicsDevice.Clear(new Color(6, 12, 21));

        var bounds = new Rectangle(0, 0, surface.Width, surface.Height);
        var captionTop = bounds.Height - RoomCaptionHeight;
        var picture = new Rectangle(0, 0, bounds.Width, captionTop);

        // The photograph gets its own pass with linear sampling: a 1920-wide frame scaled
        // into a panel a third that size is a mess under the point sampling the glyphs
        // need, and the two cannot share one batch.
        var frame = _roomTexture;
        if (frame != null)
        {
            renderer.Begin(SamplerState.LinearClamp);
            try
            {
                renderer.DrawTexture(frame, Fit(frame.Width, frame.Height, picture), Color.White);
            }
            finally
            {
                renderer.End();
            }
        }

        renderer.Begin();
        try
        {
            if (frame == null)
            {
                renderer.DrawTextCentred(
                    renderer.Heading,
                    "NO PICTURE",
                    picture.Center.X,
                    picture.Center.Y - (int)(renderer.Heading.LineHeight / 2f),
                    Theme.Slate);
            }

            renderer.FillRectangle(new Rectangle(0, captionTop, bounds.Width, RoomCaptionHeight), Theme.PanelRaised);
            renderer.FillRectangle(new Rectangle(0, captionTop, bounds.Width, 1), Theme.Divider);

            renderer.DrawText(
                renderer.Heading,
                "THE ROOM",
                new Vector2(Padding, captionTop + 6),
                Theme.Cyan);

            renderer.DrawText(
                renderer.Body,
                _roomStatus,
                new Vector2(Padding, captionTop + 8 + renderer.Heading.LineHeight),
                Theme.TextDim);

            var action = _settings.RoomWatchEnabled ? "Click or F3 to look now" : "Settings · F10";
            renderer.DrawText(
                renderer.Body,
                action,
                new Vector2(Padding, captionTop + 10 + renderer.Heading.LineHeight + renderer.Body.LineHeight),
                Theme.WithAlpha(Theme.Cyan, 0.75f));
        }
        finally
        {
            renderer.End();
        }
    }

    /// <summary>Largest rectangle of the source's aspect that fits inside the bounds, centred.</summary>
    private static Rectangle Fit(int sourceWidth, int sourceHeight, Rectangle bounds)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return bounds;
        }

        var scale = Math.Min((float)bounds.Width / sourceWidth, (float)bounds.Height / sourceHeight);
        var width = Math.Max(1, (int)(sourceWidth * scale));
        var height = Math.Max(1, (int)(sourceHeight * scale));

        return new Rectangle(
            bounds.X + (bounds.Width - width) / 2,
            bounds.Y + (bounds.Height - height) / 2,
            width,
            height);
    }

    private void DrawSpatialOverlay(
        TextRenderer renderer,
        Rectangle viewport,
        SpatialSceneRenderer spatialScene,
        AvatarState avatarState)
    {
        renderer.Begin();
        try
        {
            DrawSceneCaptions(renderer, GraphicsDevice.Viewport, spatialScene);

            // The hint says what the current mode does, because the two modes take the
            // same buttons and mean different things by them. A person who has just
            // clicked into the scene and lost their cursor needs the way out on screen.
            var hint = _sceneFocus == SceneFocus.Fly
                ? "WALKING  ·  WASD move  ·  Q/E height  ·  Shift run  ·  mouse look  ·  click a panel or Esc to stop"
                : "SPATIAL  ·  click away from a panel to walk  ·  R-drag move  ·  M-drag / Ctrl-wheel yaw  ·  Shift-wheel depth  ·  Ctrl+R reset";
            var hintWidth = renderer.Body.MeasureWidth(hint);
            var hintBounds = new Rectangle(
                Math.Max(Padding, (int)((viewport.Width - hintWidth) / 2f) - 14),
                viewport.Bottom - 37,
                (int)hintWidth + 28,
                25);
            renderer.FillRectangle(hintBounds, new Color(7, 16, 27, 220));
            renderer.DrawRectangleOutline(hintBounds, Theme.WithAlpha(Theme.Cyan, 0.5f));
            renderer.DrawTextCentred(
                renderer.Body,
                hint,
                hintBounds.Center.X,
                hintBounds.Y + 4,
                Theme.TextDim);

            var avatarLabel = spatialScene.ProjectAvatarLabel(GraphicsDevice.Viewport);
            const string name = "TAL NINE THOUSAND  ·  ";
            var state = avatarState.ToString().ToUpperInvariant();
            var totalWidth = renderer.Body.MeasureWidth(name) + renderer.Body.MeasureWidth(state);
            var labelX = avatarLabel.X - totalWidth / 2f;
            renderer.DrawText(renderer.Body, name, new Vector2(labelX, avatarLabel.Y), Theme.Director);
            renderer.DrawText(
                renderer.Body,
                state,
                new Vector2(labelX + renderer.Body.MeasureWidth(name), avatarLabel.Y),
                Theme.TextDim);

            DrawCrosshair(renderer, viewport);
        }
        finally
        {
            renderer.End();
        }
    }

    /// <summary>
    /// The aiming point while walking.
    ///
    /// Necessary rather than decorative: in walking mode the pointer is hidden and pinned
    /// to the centre of the window, so without this there is nothing on screen saying
    /// where a click will land.
    /// </summary>
    private void DrawCrosshair(TextRenderer renderer, Rectangle viewport)
    {
        if (_sceneFocus != SceneFocus.Fly)
        {
            return;
        }

        var centre = viewport.Center;
        var colour = _hoveredPanelName == null ? Theme.WithAlpha(Theme.Cyan, 0.55f) : Theme.Cyan;

        const int Arm = 9;
        const int Gap = 3;
        renderer.FillRectangle(new Rectangle(centre.X - Arm, centre.Y, Arm - Gap, 1), colour);
        renderer.FillRectangle(new Rectangle(centre.X + Gap + 1, centre.Y, Arm - Gap, 1), colour);
        renderer.FillRectangle(new Rectangle(centre.X, centre.Y - Arm, 1, Arm - Gap), colour);
        renderer.FillRectangle(new Rectangle(centre.X, centre.Y + Gap + 1, 1, Arm - Gap), colour);

        if (_hoveredPanelName == null)
        {
            return;
        }

        var label = $"{_hoveredPanelName} · click";
        renderer.DrawTextCentred(renderer.Body, label, centre.X, centre.Y + Arm + 8, Theme.TextDim);
    }

    private AvatarState ResolveAvatarState()
    {
        if (_audio?.IsPlaying == true)
        {
            return AvatarState.Speaking;
        }

        if (_pendingDictations > 0)
        {
            return AvatarState.Thinking;
        }

        if (_isRecording || _wakeState is VoiceActivationState.ListeningForWakePhrase
            or VoiceActivationState.WakePhraseDetected
            or VoiceActivationState.CapturingRequest)
        {
            return AvatarState.Listening;
        }

        return _connectionState == DirectorConnectionState.Connected
            ? AvatarState.Idle
            : AvatarState.Offline;
    }

    private int DrawHeader(TextRenderer renderer, Rectangle viewport)
    {
        var bounds = new Rectangle(0, 0, viewport.Width, HeaderHeight);
        renderer.FillRectangle(bounds, Theme.Panel);
        renderer.FillRectangle(new Rectangle(0, bounds.Bottom - 1, viewport.Width, 1), Theme.Divider);

        var textY = bounds.Y + (HeaderHeight - renderer.Heading.LineHeight) / 2f;
        renderer.DrawText(renderer.Heading, "Automaton Director", new Vector2(Padding, textY), Theme.Text);

        var bodyY = bounds.Y + (HeaderHeight - renderer.Body.LineHeight) / 2f;

        // Right-aligned, laid out right to left: the settings button first, then the
        // device name beside it.
        const string SettingsLabel = "Settings · F10";
        var settingsWidth = (int)renderer.Body.MeasureWidth(SettingsLabel) + 24;
        _settingsButtonBounds = new Rectangle(
            viewport.Width - Padding - settingsWidth,
            bounds.Y + (HeaderHeight - ButtonHeight) / 2,
            settingsWidth,
            ButtonHeight);

        renderer.FillRectangle(_settingsButtonBounds, Theme.PanelRaised);
        renderer.DrawRectangleOutline(_settingsButtonBounds, _settingsOpen ? Theme.Cyan : Theme.Divider);
        renderer.DrawText(
            renderer.Body,
            SettingsLabel,
            new Vector2(_settingsButtonBounds.X + 12, bodyY),
            _settingsOpen ? Theme.Cyan : Theme.TextDim);

        var deviceName = _settings.DeviceName;
        var deviceWidth = renderer.Body.MeasureWidth(deviceName);
        renderer.DrawText(
            renderer.Body,
            deviceName,
            new Vector2(_settingsButtonBounds.X - Padding - deviceWidth, bodyY),
            Theme.TextDim);

        return bounds.Bottom;
    }

    private int DrawStatusStrip(TextRenderer renderer, Rectangle viewport, int top)
    {
        var bounds = new Rectangle(0, top, viewport.Width, StatusHeight);
        renderer.FillRectangle(bounds, Theme.Background);

        var (label, accent) = DescribeConnection();

        // A filled dot reads as a state far faster than the word next to it does.
        var dotSize = 8;
        var dotY = bounds.Y + (StatusHeight - dotSize) / 2;
        renderer.FillRectangle(new Rectangle(Padding, dotY, dotSize, dotSize), accent);

        var textY = bounds.Y + (StatusHeight - renderer.Body.LineHeight) / 2f;
        var x = Padding + dotSize + 8;
        x += (int)renderer.DrawText(renderer.Body, label, new Vector2(x, textY), accent);

        var detail = string.IsNullOrWhiteSpace(_connectionMessage) ? string.Empty : $" — {_connectionMessage}";
        renderer.DrawText(renderer.Body, detail, new Vector2(x, textY), Theme.TextDim);

        // Wake state lives on the right of the same strip: it is a background condition,
        // not an event, so it belongs beside the connection rather than in the transcript.
        var wakeLabel = DescribeWake();
        if (!string.IsNullOrEmpty(wakeLabel))
        {
            var wakeWidth = renderer.Body.MeasureWidth(wakeLabel);
            renderer.DrawText(
                renderer.Body,
                wakeLabel,
                new Vector2(viewport.Width - Padding - wakeWidth, textY),
                _wakeState == VoiceActivationState.ListeningForWakePhrase ? Theme.Lime : Theme.TextDim);
        }

        return bounds.Bottom;
    }

    private int DrawTargetRow(TextRenderer renderer, Rectangle viewport, int top)
    {
        var bounds = new Rectangle(0, top, viewport.Width, TargetRowHeight);
        var textY = bounds.Y + (TargetRowHeight - renderer.Body.LineHeight) / 2f;

        var hostName = DescribeTarget();
        var buttonLabel = $"▸ {hostName}";
        var buttonWidth = (int)renderer.Body.MeasureWidth(buttonLabel) + 24;

        _targetButtonBounds = new Rectangle(Padding, bounds.Y + (TargetRowHeight - ButtonHeight) / 2, buttonWidth, ButtonHeight);

        var accent = _attached ? Theme.Lime : Theme.Amber;
        renderer.FillRectangle(_targetButtonBounds, Theme.Panel);
        renderer.DrawRectangleOutline(_targetButtonBounds, accent);
        renderer.DrawText(
            renderer.Body,
            buttonLabel,
            new Vector2(_targetButtonBounds.X + 12, textY),
            accent);

        var hint = _hosts.Count > 1 ? "Tab to switch host" : string.Empty;
        var attachLine = _attached ? "Attached" : string.IsNullOrWhiteSpace(_attachMessage) ? "Not attached" : _attachMessage;

        var x = _targetButtonBounds.Right + 14;
        x += (int)renderer.DrawText(renderer.Body, attachLine, new Vector2(x, textY), _attached ? Theme.Lime : Theme.TextDim);

        if (!string.IsNullOrEmpty(hint))
        {
            renderer.DrawText(renderer.Body, $"   ·   {hint}", new Vector2(x, textY), Theme.TextDim);
        }

        renderer.FillRectangle(new Rectangle(0, bounds.Bottom - 1, viewport.Width, 1), Theme.Divider);
        return bounds.Bottom;
    }

    private void DrawTranscript(TextRenderer renderer, Rectangle bounds)
    {
        _transcriptBounds = bounds;
        renderer.FillRectangle(bounds, Theme.Background);

        if (bounds.Height <= 0)
        {
            return;
        }

        var lineHeight = renderer.Body.LineHeight;
        var gutter = MeasureGutter(renderer);
        var textWidth = bounds.Width - gutter - Padding * 2;
        if (textWidth <= 0)
        {
            return;
        }

        // Measured before drawing, because sticking to the bottom needs the total height
        // and the wrap is cached so measuring costs nothing the draw would not pay anyway.
        _transcriptContentHeight = MeasureTranscript(renderer, textWidth, lineHeight);

        var maximumScroll = Math.Max(0f, _transcriptContentHeight - bounds.Height);
        if (_stickToBottom)
        {
            _scrollOffset = maximumScroll;
        }

        _scrollOffset = Math.Clamp(_scrollOffset, 0f, maximumScroll);

        var y = bounds.Y + Padding - _scrollOffset;

        foreach (var entry in _transcript)
        {
            var lines = renderer.Wrap(renderer.Body, entry.Text, textWidth);
            var blockHeight = Math.Max(1, lines.Count) * lineHeight + 6f;

            // Entries scrolled out of view are skipped rather than drawn and clipped: a
            // long session has thousands of them and only a screenful is visible.
            if (y + blockHeight >= bounds.Y && y <= bounds.Bottom)
            {
                DrawTranscriptEntry(renderer, entry, lines, bounds, y, lineHeight, gutter);
            }

            y += blockHeight;
        }

        // The scrollbar only appears when there is somewhere to scroll to.
        if (maximumScroll > 0f)
        {
            DrawScrollbar(renderer, bounds, maximumScroll);
        }
    }

    private void DrawTranscriptEntry(
        TextRenderer renderer,
        TranscriptEntry entry,
        IReadOnlyList<string> lines,
        Rectangle bounds,
        float y,
        float lineHeight,
        float gutter)
    {
        renderer.DrawText(renderer.Body, entry.Who, new Vector2(bounds.X + Padding, y), entry.Accent);

        var timestampWidth = renderer.Body.MeasureWidth(entry.Timestamp);
        renderer.DrawText(
            renderer.Body,
            entry.Timestamp,
            new Vector2(bounds.X + Padding + gutter - timestampWidth - GutterTrailing, y),
            Theme.Divider);

        var textX = bounds.X + Padding + gutter;
        var lineY = y;

        foreach (var line in lines)
        {
            renderer.DrawText(renderer.Body, line, new Vector2(textX, lineY), entry.TextColor);
            lineY += lineHeight;
        }
    }

    private float MeasureTranscript(TextRenderer renderer, float textWidth, float lineHeight)
    {
        var total = Padding * 2f;

        foreach (var entry in _transcript)
        {
            var lines = renderer.Wrap(renderer.Body, entry.Text, textWidth);
            total += Math.Max(1, lines.Count) * lineHeight + 6f;
        }

        return total;
    }

    private void DrawScrollbar(TextRenderer renderer, Rectangle bounds, float maximumScroll)
    {
        const int TrackWidth = 4;

        var trackX = bounds.Right - TrackWidth - 4;
        renderer.FillRectangle(new Rectangle(trackX, bounds.Y, TrackWidth, bounds.Height), Theme.Panel);

        var visibleFraction = bounds.Height / Math.Max(1f, _transcriptContentHeight);
        var thumbHeight = Math.Max(24, (int)(bounds.Height * visibleFraction));
        var scrolledFraction = _scrollOffset / maximumScroll;
        var thumbY = bounds.Y + (int)((bounds.Height - thumbHeight) * scrolledFraction);

        renderer.FillRectangle(new Rectangle(trackX, thumbY, TrackWidth, thumbHeight), Theme.Divider);
    }

    private void DrawComposer(TextRenderer renderer, Rectangle bounds)
    {
        renderer.FillRectangle(bounds, Theme.Panel);
        renderer.FillRectangle(new Rectangle(bounds.X, bounds.Y, bounds.Width, 1), Theme.Divider);

        var inner = new Rectangle(
            bounds.X + Padding,
            bounds.Y + Padding,
            bounds.Width - Padding * 2,
            bounds.Height - Padding * 2);

        var lineHeight = renderer.Body.LineHeight;

        if (_composer.IsEmpty)
        {
            // Always the same static hint. It used to switch to "Listening…" while
            // recording, which said the same thing as the status line under the buttons
            // and the auto-send line beside it - three copies of one message.
            var hint = $"Type, or hold {PushToTalkKey} to talk. Enter sends, Shift+Enter is a new line.";

            renderer.DrawText(renderer.Body, hint, new Vector2(inner.X, inner.Y), Theme.Divider);
            DrawCaret(renderer, new Vector2(inner.X, inner.Y), lineHeight);
        }
        else
        {
            DrawComposerText(renderer, inner, lineHeight);
        }
    }

    private void DrawComposerText(TextRenderer renderer, Rectangle inner, float lineHeight)
    {
        var lines = renderer.Wrap(renderer.Body, _composer.Text, inner.Width);

        // A composed message longer than the box shows its tail: that is where the caret
        // is and where dictated words land.
        var visibleLines = Math.Max(1, (int)((inner.Height - lineHeight) / lineHeight));
        var firstLine = Math.Max(0, lines.Count - visibleLines);

        float y = inner.Y;
        for (var index = firstLine; index < lines.Count; index++)
        {
            var lineWidth = renderer.DrawText(renderer.Body, lines[index], new Vector2(inner.X, y), Theme.Text);

            if (index == lines.Count - 1 && _composer.Caret >= _composer.Text.Length)
            {
                DrawCaret(renderer, new Vector2(inner.X + lineWidth, y), lineHeight);
            }

            y += lineHeight;
        }
    }

    private void DrawCaret(TextRenderer renderer, Vector2 position, float lineHeight)
    {
        // Blinking on a half-second cycle, from the same monotonic clock the auto-send
        // uses, so it does not depend on frame rate.
        if ((int)(_elapsedMs / 500) % 2 != 0)
        {
            return;
        }

        renderer.FillRectangle(new Rectangle((int)position.X + 1, (int)position.Y, 2, (int)lineHeight), Theme.Cyan);
    }

    /// <summary>
    /// The round controls: Clear and Send flanking a large hold-to-talk button, as on the
    /// phone. Laid out from the centre outward so the talk button stays put when the
    /// window is resized - it is the one the hand goes to without looking.
    /// </summary>
    private void DrawControlRow(TextRenderer renderer, Rectangle bounds)
    {
        renderer.FillRectangle(bounds, Theme.Panel);
        renderer.FillRectangle(new Rectangle(bounds.X, bounds.Y, bounds.Width, 1), Theme.Divider);

        var centreY = bounds.Y + bounds.Height / 2f;
        var centreX = bounds.X + bounds.Width / 2f;

        // The talk button shrinks with a short window rather than overflowing the strip.
        var talkRadius = MathF.Min(TalkButtonRadius, bounds.Height / 2f - HaloMargin);

        // Sized to their captions rather than to a fraction of the talk button, so the
        // words stay inside the rims whatever font the machine actually had installed.
        var sideRadius = MathF.Max(
            NeonCircleButton.RadiusForCaption(renderer, "CLEAR"),
            NeonCircleButton.RadiusForCaption(renderer, "SEND"));

        sideRadius = MathF.Min(sideRadius, talkRadius * 0.8f);

        // Clear of the talk button's halo, which reaches to 1.34 of its radius. A gap
        // matched exactly to that put the side rims on the glow's edge and made the three
        // buttons read as one joined shape.
        var gap = talkRadius * 0.46f;

        _talkButton = new NeonCircleButton(new Vector2(centreX, centreY), talkRadius);
        _clearButton = new NeonCircleButton(new Vector2(centreX - talkRadius - gap - sideRadius, centreY), sideRadius);
        _sendButton = new NeonCircleButton(new Vector2(centreX + talkRadius + gap + sideRadius, centreY), sideRadius);

        DrawTalkButton(renderer);

        _clearButton.Draw(
            renderer,
            Theme.TextDim,
            Theme.Violet,
            "CLEAR",
            subCaption: null,
            glow: 0.18f,
            pressed: _clearButtonHeld,
            enabled: !_composer.IsEmpty);

        // Send is lit only when there is somewhere to send to and something to send, so
        // the button itself answers "why did nothing happen".
        var canSend = _attached && !_composer.IsEmpty;
        _sendButton.Draw(
            renderer,
            canSend ? Theme.Lime : Theme.TextDim,
            Theme.Cyan,
            "SEND",
            subCaption: null,
            glow: canSend ? 0.45f : 0.15f,
            pressed: _sendButtonHeld,
            enabled: canSend);

        DrawControlStatus(renderer, bounds, centreX, talkRadius);
    }

    private void DrawTalkButton(TextRenderer renderer)
    {
        var accent = _isRecording ? Theme.Cyan : Theme.Magenta;
        var counter = _isRecording ? Theme.Magenta : Theme.Violet;

        // Breathing while recording, steady otherwise - the same tell the phone gives.
        var glow = _isRecording
            ? 0.25f + 0.75f * (0.5f + 0.5f * MathF.Sin((float)(_elapsedMs / 760.0 * Math.PI)))
            : 0.35f;

        var ripple = _rippleStartMs < 0
            ? -1f
            : (float)((_elapsedMs - _rippleStartMs) / RippleDurationMs);

        _talkButton.Draw(
            renderer,
            accent,
            counter,
            _isRecording ? "REC" : "HOLD",
            _isRecording ? "RELEASE" : "TO TALK",
            glow,
            ripple,
            pressed: _isRecording);
    }

    /// <summary>
    /// The auto-send line under the cluster, and the auto-send toggle beside it. The
    /// toggle stays rectangular: it is a setting, not an action, and making it a third
    /// circle would give it the weight of one.
    /// </summary>
    private void DrawControlStatus(TextRenderer renderer, Rectangle bounds, float centreX, float talkRadius)
    {
        // One line, one owner. Capture and transcription state wins while it is happening,
        // because the auto-send line is describing the same moment from a less useful
        // angle - it says "Listening…" during a recording, which is exactly what the
        // dictation hint already says, only with less in it.
        var statusLine = _dictationHint;
        var statusColor = _pendingDictations > 0 ? Theme.Amber : Theme.Cyan;

        // While live voice runs, the line is its: what it is doing, or the words being heard.
        if (_live?.IsOn == true)
        {
            statusLine = string.IsNullOrEmpty(_liveLine) ? "Live voice" : _liveLine;
            statusColor = Theme.Lime;
        }

        if (string.IsNullOrEmpty(statusLine))
        {
            statusLine = string.IsNullOrEmpty(_autoSendLine)
                ? (_settings.AutoSendEnabled
                    ? $"Armed · pause {DirectorAutoSend.FormatSeconds(_settings.AutoSendPauseMs)}"
                    : $"Hold {PushToTalkKey} or the button to talk. Enter sends.")
                : _autoSendLine;

            statusColor = Theme.TextDim;
        }

        renderer.DrawTextCentred(
            renderer.Body,
            statusLine,
            centreX,
            bounds.Bottom - renderer.Body.LineHeight - 6,
            statusColor);

        var autoLabel = _settings.AutoSendEnabled ? "Auto ▸ on" : "Auto ▸ off";
        var autoAccent = _settings.AutoSendEnabled ? Theme.Lime : Theme.TextDim;
        var autoWidth = (int)renderer.Body.MeasureWidth(autoLabel) + 26;

        _autoSendButtonBounds = new Rectangle(
            bounds.Right - Padding - autoWidth,
            bounds.Y + (bounds.Height - ButtonHeight) / 2,
            autoWidth,
            ButtonHeight);

        renderer.FillRectangle(_autoSendButtonBounds, Theme.PanelRaised);
        renderer.DrawRectangleOutline(_autoSendButtonBounds, autoAccent);
        renderer.DrawText(
            renderer.Body,
            autoLabel,
            new Vector2(_autoSendButtonBounds.X + 13, _autoSendButtonBounds.Y + (ButtonHeight - renderer.Body.LineHeight) / 2f),
            autoAccent);

        // Live voice, left of the auto-send toggle: filled while on.
        var liveOn = _live?.IsOn == true;
        var liveLabel = liveOn ? $"Live ● ({LiveKey})" : $"Live ({LiveKey})";
        var liveWidth = (int)renderer.Body.MeasureWidth(liveLabel) + 26;
        _liveButtonBounds = new Rectangle(
            _autoSendButtonBounds.X - 10 - liveWidth,
            _autoSendButtonBounds.Y,
            liveWidth,
            ButtonHeight);
        renderer.FillRectangle(_liveButtonBounds, liveOn ? Theme.Lime : Theme.PanelRaised);
        renderer.DrawRectangleOutline(_liveButtonBounds, Theme.Lime);
        renderer.DrawText(
            renderer.Body,
            liveLabel,
            new Vector2(_liveButtonBounds.X + 13, _liveButtonBounds.Y + (ButtonHeight - renderer.Body.LineHeight) / 2f),
            liveOn ? Theme.Background : Theme.Lime);

    }

    private Rectangle DrawButton(TextRenderer renderer, ref int x, int y, string label, Color accent, bool filled)
    {
        var width = (int)renderer.Body.MeasureWidth(label) + 26;
        var bounds = new Rectangle(x, y, width, ButtonHeight);

        renderer.FillRectangle(bounds, filled ? accent : Theme.PanelRaised);
        renderer.DrawRectangleOutline(bounds, accent);
        renderer.DrawText(
            renderer.Body,
            label,
            new Vector2(bounds.X + 13, bounds.Y + (ButtonHeight - renderer.Body.LineHeight) / 2f),
            filled ? Theme.Background : accent);

        x += width + 10;
        return bounds;
    }

    private (string Label, Color Accent) DescribeConnection() => _connectionState switch
    {
        DirectorConnectionState.Connected => ("Online", Theme.Lime),
        DirectorConnectionState.Connecting => ("Connecting", Theme.Amber),
        DirectorConnectionState.Authenticating => ("Authenticating", Theme.Amber),
        DirectorConnectionState.Retrying => ("Reconnecting", Theme.Amber),
        DirectorConnectionState.Error => ("Offline", Theme.Alarm),
        _ => ("Idle", Theme.TextDim)
    };

    private string DescribeWake()
    {
        if (!_settings.WakeWordEnabled)
        {
            return string.Empty;
        }

        return _wakeState switch
        {
            VoiceActivationState.ListeningForWakePhrase => $"Say “{_settings.WakePhrase}”",
            VoiceActivationState.WakePhraseDetected => "Wake phrase heard",
            VoiceActivationState.CapturingRequest => "Listening",
            VoiceActivationState.Unavailable => "Wake word unavailable",
            VoiceActivationState.Error => "Wake word failed",
            _ => string.IsNullOrEmpty(_wakeDetail) ? "Wake word off" : _wakeDetail
        };
    }

    private string DescribeTarget()
    {
        if (_hosts.Count == 0)
        {
            return "No Director on this network";
        }

        var target = _session?.TargetDeviceId ?? string.Empty;
        foreach (var host in _hosts)
        {
            if (string.Equals(host.DeviceId, target, StringComparison.Ordinal))
            {
                return host.DeviceName;
            }
        }

        return _hosts[0].DeviceName;
    }
}
