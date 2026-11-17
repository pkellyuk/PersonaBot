using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

/// <summary>
/// What the AI does with the mouse and keyboard on the screen on show, for the bots to act out: they fly to the AI's
/// pointer, poke when it clicks and tap away when it types, so the person sees the bot doing the work.
/// </summary>
public sealed partial class PersonaBotView
{
    /// <summary>One thing the AI did: "move", "click" or "type", at guest screen pixels (typing: where its pointer is).</summary>
    public readonly record struct AiAction(string Kind, double X, double Y);

    /// <summary>The AI acted on the screen a view is showing (raised on the UI thread).</summary>
    public static event Action<PersonaBotView, AiAction>? AiActed;

    private ScreenPoint? _aiAt;

    /// <summary>When (Environment.TickCount64) any bot last moved, clicked or typed on a screen on show; 0 for never.</summary>
    public static long LastAiActionAt { get; private set; }

    /// <summary>Tells the bots what the AI just did; <paramref name="at"/> is null for typing (at its pointer).</summary>
    private void NoteAiAction(string kind, ScreenPoint? at)
    {
        LastAiActionAt = Environment.TickCount64;
        if (at is { } point) _aiAt = point;
        if (_aiAt is not { } where) return;
        AiActed?.Invoke(this, new AiAction(kind, where.X, where.Y));
    }

    /// <summary>The bot typed or pressed keys: the bots act it out where its pointer is.</summary>
    private void OnBotInput(string tool)
    {
        if (tool is not ("cu_type" or "cu_key")) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => NoteAiAction("type", null));
    }
}
