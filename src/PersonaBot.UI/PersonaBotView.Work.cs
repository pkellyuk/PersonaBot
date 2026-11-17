using System.Diagnostics;

namespace PersonaBot;

/// <summary>
/// What the open bot's AI is doing when it isn't using the desktop, for the bot on screen to act out
/// (Mascot/MascotActor.Work.cs): writing code, running commands, reading (files, or looking at the screen), planning,
/// or thinking between steps. Only the chat on screen counts; background bots show in the timeline instead.
/// </summary>
public sealed partial class PersonaBotView
{
    /// <summary>How long a tool call keeps its kind of work going after it starts (tools are often quick).</summary>
    private const long WorkHoldMilliseconds = 4000;

    private Mascot.MascotActor.Work _lastWork = Mascot.MascotActor.Work.Think;
    private long _lastWorkAt;

    /// <summary>
    /// The kind of work to act out now, or null when the open bot isn't working (nothing running, or paused for the
    /// person): the last tool's kind for a few seconds after it starts, else thinking.
    /// </summary>
    public Mascot.MascotActor.Work? WorkNow =>
        _run == null || _pauseReady ? null
        : Environment.TickCount64 - _lastWorkAt < WorkHoldMilliseconds ? _lastWork
        : Mascot.MascotActor.Work.Think;

    /// <summary>The kind of work a tool is: null for the desktop's mouse and keyboard (the bot follows the AI's pointer for those).</summary>
    internal static Mascot.MascotActor.Work? WorkFor(string tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return tool switch
        {
            "write" => Mascot.MascotActor.Work.Code,
            "bash" => Mascot.MascotActor.Work.Run,
            "read" or "cu_screenshot" or "cu_grid" or "cu_zoom_out" or "cu_find_text" or "cu_peek" or "cu_tags" or "cu_snapshot"
                or "find_in_recordings" => Mascot.MascotActor.Work.Read,
            "task_list" or "calendar" => Mascot.MascotActor.Work.Plan,
            _ when tool.StartsWith("cu_", StringComparison.Ordinal) || tool.StartsWith("guide_", StringComparison.Ordinal) => null,
            _ => Mascot.MascotActor.Work.Think
        };
    }

    /// <summary>A tool call started: when it's the open chat's, its kind of work is acted out.</summary>
    private void NoteToolStarted(string tool, string? chatId)
    {
        if (chatId == null || _chatStore == null || chatId != _chatStore.ActiveId || WorkFor(tool) is not { } work) return;
        if (work != _lastWork) Trace.WriteLine($"PersonaBotView.NoteToolStarted: {tool} in the open chat: {work}");
        _lastWork = work;
        _lastWorkAt = Environment.TickCount64;
    }
}
