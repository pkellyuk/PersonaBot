using Automaton.Core.Director;
using Automaton.Core.Voice;
using Automaton.WindowsDirector.Rendering;
using Microsoft.Xna.Framework;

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
    private const int ControlRowHeight = 46;
    private const int ButtonHeight = 30;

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
        GraphicsDevice.Clear(Theme.Background);

        var renderer = _renderer;
        if (renderer == null)
        {
            // LoadContent has not run yet. A cleared window is the honest thing to show.
            base.Draw(gameTime);
            return;
        }

        var viewport = GraphicsDevice.Viewport.Bounds;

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

        base.Draw(gameTime);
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
            var hint = _isRecording
                ? "Listening…"
                : $"Type, or hold {PushToTalkKey} to talk. Enter sends, Shift+Enter is a new line.";

            renderer.DrawText(renderer.Body, hint, new Vector2(inner.X, inner.Y), Theme.Divider);
            DrawCaret(renderer, new Vector2(inner.X, inner.Y), lineHeight);
        }
        else
        {
            DrawComposerText(renderer, inner, lineHeight);
        }

        // The dictation hint sits at the bottom of the composer, where the eye already is.
        if (!string.IsNullOrEmpty(_dictationHint))
        {
            renderer.DrawText(
                renderer.Body,
                _dictationHint,
                new Vector2(inner.X, bounds.Bottom - lineHeight - 6),
                _pendingDictations > 0 ? Theme.Amber : Theme.TextDim);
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

    private void DrawControlRow(TextRenderer renderer, Rectangle bounds)
    {
        renderer.FillRectangle(bounds, Theme.Panel);
        renderer.FillRectangle(new Rectangle(bounds.X, bounds.Y, bounds.Width, 1), Theme.Divider);

        var buttonY = bounds.Y + (bounds.Height - ButtonHeight) / 2;
        var x = Padding;

        var talkLabel = _isRecording ? "● Recording" : $"Hold {PushToTalkKey} · Talk";
        _talkButtonBounds = DrawButton(renderer, ref x, buttonY, talkLabel, _isRecording ? Theme.Alarm : Theme.Cyan, _isRecording);

        _sendButtonBounds = DrawButton(renderer, ref x, buttonY, "Send", _attached ? Theme.Lime : Theme.Divider, false);
        _clearButtonBounds = DrawButton(renderer, ref x, buttonY, "Clear", Theme.TextDim, false);

        var autoAccent = _settings.AutoSendEnabled ? Theme.Lime : Theme.TextDim;
        _autoSendButtonBounds = DrawButton(
            renderer,
            ref x,
            buttonY,
            _settings.AutoSendEnabled ? "Auto ▸ on" : "Auto ▸ off",
            autoAccent,
            false);

        var statusLine = string.IsNullOrEmpty(_autoSendLine)
            ? (_settings.AutoSendEnabled ? $"Armed · pause {DirectorAutoSend.FormatSeconds(_settings.AutoSendPauseMs)}" : "Hold to talk, then press Send.")
            : _autoSendLine;

        renderer.DrawText(
            renderer.Body,
            statusLine,
            new Vector2(x + 8, bounds.Y + (bounds.Height - renderer.Body.LineHeight) / 2f),
            Theme.TextDim);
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
