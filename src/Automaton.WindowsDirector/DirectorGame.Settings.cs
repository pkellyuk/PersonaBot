using Automaton.Core.Services;
using Automaton.WindowsDirector.Rendering;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace Automaton.WindowsDirector;

/// <summary>
/// The settings overlay: its key handling, its drawing, and what has to be rebuilt when
/// something in it changes.
/// </summary>
public sealed partial class DirectorGame
{
    private const int SettingsRowHeight = 38;
    private const int SettingsLabelWidth = 190;

    /// <summary>Room at the foot of the panel for the focused row's hint and the file path.</summary>
    private const int SettingsFooterHeight = 86;

    private SettingsScreen? _settingsScreen;
    private bool _settingsOpen;
    private Rectangle _settingsButtonBounds;

    private void ToggleSettings()
    {
        if (_settingsOpen)
        {
            CloseSettings();
            return;
        }

        AutomatonDebug.LogInfo("DirectorGame.ToggleSettings: opening");

        _settingsScreen ??= new SettingsScreen(
            _settings,
            WindowsDirectorAudio.DescribeInputDevices,
            () => _cameras);

        // Cameras come and go while the client is running, and the list is only ever read
        // from behind this overlay - so this is the moment it is worth an enumeration.
        RefreshCameras();

        _settingsOpen = true;

        // A countdown that fires while the user is typing their shared key would send the
        // composed message at them from behind the overlay.
        _autoSend.Cancel();
    }

    private void CloseSettings()
    {
        AutomatonDebug.LogInfo("DirectorGame.CloseSettings: Entry");

        _settingsOpen = false;

        var screen = _settingsScreen;
        if (screen == null)
        {
            return;
        }

        // The row still being typed into has not been written yet.
        screen.CommitFocused();

        if (screen.ConnectionSettingsChanged)
        {
            RestartConnection();
        }

        if (screen.WakeSettingsChanged)
        {
            StartWakeIfEligible();
        }

        if (screen.RoomSettingsChanged)
        {
            ReconfigureRoomWatch();
        }

        screen.AcknowledgeChanges();
        TouchAutoSend();

        AutomatonDebug.LogInfo("DirectorGame.CloseSettings: Exit");
    }

    /// <summary>
    /// Tears the connection down and builds it again.
    ///
    /// A nudge is not enough: the transport reads the address and key when it attempts a
    /// connection, so a socket that is already up would keep talking to the old master
    /// with the old key until something else happened to drop it.
    /// </summary>
    private void RestartConnection()
    {
        AutomatonDebug.LogInfo("DirectorGame.RestartConnection: Entry");

        AddSystem(_settings.IsComplete
            ? $"Reconnecting to {_settings.Server}:{_settings.Port}…"
            : "Not configured. Set the master address, port and shared key.");

        _ = RestartConnectionAsync();

        AutomatonDebug.LogInfo("DirectorGame.RestartConnection: Exit");
    }

    private async Task RestartConnectionAsync()
    {
        try
        {
            var client = _client;
            if (client == null)
            {
                return;
            }

            // Detach first, so the host we were attached to stops treating this client as
            // present rather than discovering it when the socket drops.
            if (_session != null && _attached)
            {
                await _session.DetachAsync();
            }

            await client.StopAsync();

            Post(() =>
            {
                _attached = false;
                _lastAttachAccepted = null;
                _lastAttachMessage = string.Empty;
                _hosts = [];
            });

            client.Start();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorGame.RestartConnectionAsync: {ex.GetType().Name}: {ex.Message}");
            Post(() => AddProblem($"The connection could not be restarted: {ex.Message}"));
        }
    }

    /// <summary>
    /// Keys, while the overlay is open. It takes every key: an overlay that let Enter
    /// through would send the message behind it.
    /// </summary>
    private void UpdateSettingsKeyboard(KeyboardState keyboard)
    {
        var screen = _settingsScreen;
        if (screen == null)
        {
            return;
        }

        if (WasPressed(keyboard, Keys.Escape) || WasPressed(keyboard, Keys.F10))
        {
            CloseSettings();
            return;
        }

        if (WasPressed(keyboard, Keys.Down) || WasPressed(keyboard, Keys.Tab) || WasPressed(keyboard, Keys.Enter))
        {
            screen.MoveDown();
        }

        if (WasPressed(keyboard, Keys.Up))
        {
            screen.MoveUp();
        }

        if (WasPressed(keyboard, Keys.Left))
        {
            screen.StepFocused(-1);
        }

        if (WasPressed(keyboard, Keys.Right))
        {
            screen.StepFocused(1);
        }

        if (WasPressed(keyboard, Keys.Space))
        {
            screen.FlipFocused();
        }

        if (WasPressed(keyboard, Keys.Back))
        {
            screen.Backspace();
        }
    }

    private void DrawSettings(TextRenderer renderer, Rectangle viewport)
    {
        var screen = _settingsScreen;
        if (screen == null)
        {
            return;
        }

        // Dimming what is behind it, so the overlay reads as modal rather than as more UI.
        renderer.FillRectangle(viewport, new Color(0, 0, 0, 200));

        var panelHeight = Math.Min(
            viewport.Height - 60,
            70 + screen.Fields.Count * SettingsRowHeight + SettingsFooterHeight);

        var panel = new Rectangle(
            viewport.X + Math.Max(20, (viewport.Width - 760) / 2),
            viewport.Y + Math.Max(20, (viewport.Height - panelHeight) / 2),
            Math.Min(760, viewport.Width - 40),
            panelHeight);

        renderer.FillRectangle(panel, Theme.Panel);
        renderer.DrawRectangleOutline(panel, Theme.Cyan);

        var y = panel.Y + Padding;
        renderer.DrawText(renderer.Heading, "Settings", new Vector2(panel.X + Padding, y), Theme.Text);

        var closeHint = "Esc to close and apply";
        renderer.DrawText(
            renderer.Body,
            closeHint,
            new Vector2(panel.Right - Padding - renderer.Body.MeasureWidth(closeHint), y + 3),
            Theme.TextDim);

        y += (int)renderer.Heading.LineHeight + 12;
        renderer.FillRectangle(new Rectangle(panel.X + Padding, y, panel.Width - Padding * 2, 1), Theme.Divider);
        y += 10;

        // The rows outgrew the panel the moment the room watch added six of them, and the
        // ones that no longer fit were drawing straight through the footer and off the
        // bottom edge. The list scrolls to keep the focused row in view rather than the
        // panel growing, because the panel is already as tall as the surface allows.
        var rowsTop = y;
        var visibleRows = Math.Max(1, (panel.Bottom - SettingsFooterHeight - rowsTop) / SettingsRowHeight);
        var firstRow = ResolveFirstSettingsRow(screen.Focus, screen.Fields.Count, visibleRows);
        var lastRow = Math.Min(screen.Fields.Count, firstRow + visibleRows);

        for (var index = firstRow; index < lastRow; index++)
        {
            DrawSettingsRow(renderer, screen, index, panel, y);
            y += SettingsRowHeight;
        }

        DrawSettingsOverflow(renderer, panel, rowsTop, firstRow, lastRow, screen.Fields.Count);
        DrawSettingsFooter(renderer, screen, panel);
    }

    /// <summary>
    /// The first row to draw, so that the focused one is on screen.
    ///
    /// Scrolls only far enough to bring the focus into view, which keeps the list still
    /// while the user moves within the rows already visible - a list that re-centres on
    /// every keypress is much harder to read than one that only moves when it must.
    /// </summary>
    private static int ResolveFirstSettingsRow(int focus, int count, int visibleRows)
    {
        if (count <= visibleRows)
        {
            return 0;
        }

        // Keep one row of context beyond the focus wherever there is one, so the focused
        // row is never flush against the edge with no hint of what is past it.
        var first = Math.Min(focus - 1, count - visibleRows);
        return Math.Max(0, first);
    }

    /// <summary>Says how many rows are out of sight, above and below.</summary>
    private void DrawSettingsOverflow(
        TextRenderer renderer,
        Rectangle panel,
        int rowsTop,
        int firstRow,
        int lastRow,
        int count)
    {
        if (firstRow > 0)
        {
            var above = $"▲ {firstRow} more";
            renderer.DrawText(
                renderer.Body,
                above,
                new Vector2(panel.Right - Padding - renderer.Body.MeasureWidth(above), rowsTop - renderer.Body.LineHeight - 2),
                Theme.Slate);
        }

        var below = count - lastRow;
        if (below <= 0)
        {
            return;
        }

        var text = $"▼ {below} more";
        renderer.DrawText(
            renderer.Body,
            text,
            new Vector2(
                panel.Right - Padding - renderer.Body.MeasureWidth(text),
                panel.Bottom - SettingsFooterHeight - renderer.Body.LineHeight - 2),
            Theme.Slate);
    }

    /// <summary>
    /// The focused row's explanation and where the file lives, in fixed positions at the
    /// foot of the panel so neither can collide with a row.
    /// </summary>
    private void DrawSettingsFooter(TextRenderer renderer, SettingsScreen screen, Rectangle panel)
    {
        var lineHeight = renderer.Body.LineHeight;
        var footerTop = panel.Bottom - SettingsFooterHeight;

        renderer.FillRectangle(new Rectangle(panel.X + Padding, footerTop, panel.Width - Padding * 2, 1), Theme.Divider);

        var hint = screen.Fields[screen.Focus].Hint;
        if (!string.IsNullOrEmpty(hint))
        {
            // Wrapped, because a hint that runs off the panel edge is not a hint.
            var y = footerTop + 10f;
            foreach (var line in renderer.Wrap(renderer.Body, hint, panel.Width - Padding * 2))
            {
                renderer.DrawText(renderer.Body, line, new Vector2(panel.X + Padding, y), Theme.TextDim);
                y += lineHeight;
            }
        }

        renderer.DrawText(
            renderer.Body,
            $"Stored in {screen.FilePath}",
            new Vector2(panel.X + Padding, panel.Bottom - lineHeight - 10),
            Theme.Divider);
    }

    private void DrawSettingsRow(TextRenderer renderer, SettingsScreen screen, int index, Rectangle panel, int y)
    {
        var field = screen.Fields[index];
        var focused = index == screen.Focus;

        var rowBounds = new Rectangle(panel.X + Padding, y - 4, panel.Width - Padding * 2, SettingsRowHeight - 6);
        if (focused)
        {
            renderer.FillRectangle(rowBounds, Theme.PanelRaised);
            renderer.FillRectangle(new Rectangle(rowBounds.X, rowBounds.Y, 3, rowBounds.Height), Theme.Cyan);
        }

        renderer.DrawText(
            renderer.Body,
            field.Label,
            new Vector2(panel.X + Padding + 12, y),
            focused ? Theme.Text : Theme.TextDim);

        var valueX = panel.X + Padding + SettingsLabelWidth;
        var value = screen.DisplayValue(index);

        if (string.IsNullOrEmpty(value))
        {
            renderer.DrawText(renderer.Body, "(not set)", new Vector2(valueX, y), Theme.Divider);
        }
        else
        {
            var valueColor = field.Kind == SettingsFieldKind.Toggle
                ? (value == "On" ? Theme.Lime : Theme.TextDim)
                : Theme.Text;

            var width = renderer.DrawText(renderer.Body, value, new Vector2(valueX, y), valueColor);

            if (focused && screen.IsEditing)
            {
                DrawCaret(renderer, new Vector2(valueX + width, y), renderer.Body.LineHeight);
            }
        }

        // The keys that work on this row, spelled out on the row itself rather than in a
        // legend somewhere else.
        if (focused)
        {
            var keys = field.Kind switch
            {
                SettingsFieldKind.Toggle => "Space toggles",
                SettingsFieldKind.Choice => "← → to change",
                _ => "type to edit"
            };

            renderer.DrawText(
                renderer.Body,
                keys,
                new Vector2(panel.Right - Padding - 12 - renderer.Body.MeasureWidth(keys), y),
                Theme.Amber);
        }

        // The hint is deliberately not drawn under the row: a row is only tall enough for
        // one line, so a second one ran straight into the row beneath it. It goes in the
        // panel footer instead, where it has room and never moves.
    }
}
