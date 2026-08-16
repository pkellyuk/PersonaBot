using Automaton.WindowsDirector.Rendering;
using Microsoft.Xna.Framework;

namespace Automaton.WindowsDirector;

/// <summary>Who a transcript line came from, which is what decides how it is drawn.</summary>
public enum TranscriptSpeaker
{
    /// <summary>The human, as sent.</summary>
    You,

    /// <summary>The Director's spoken reply.</summary>
    Director,

    /// <summary>A worker's live status line from the host.</summary>
    Worker,

    /// <summary>This client talking about itself: connected, attached, dictation failed.</summary>
    System,

    /// <summary>Something went wrong and the user needs to know.</summary>
    Problem
}

/// <summary>One line in the conversation, with the moment it landed.</summary>
public sealed record TranscriptEntry(TranscriptSpeaker Speaker, string Text, DateTime AtLocal)
{
    public static TranscriptEntry Create(TranscriptSpeaker speaker, string? text) =>
        new(speaker, text ?? string.Empty, DateTime.Now);

    /// <summary>The label shown in the gutter.</summary>
    public string Who => Speaker switch
    {
        TranscriptSpeaker.You => "You",
        TranscriptSpeaker.Director => "Director",
        TranscriptSpeaker.Worker => "Worker",
        TranscriptSpeaker.Problem => "Problem",
        _ => "System"
    };

    /// <summary>The colour the label and text are drawn in.</summary>
    public Color Accent => Speaker switch
    {
        TranscriptSpeaker.You => Theme.Cyan,
        TranscriptSpeaker.Director => Theme.Director,
        TranscriptSpeaker.Worker => Theme.Event,
        TranscriptSpeaker.Problem => Theme.Alarm,
        _ => Theme.TextDim
    };

    /// <summary>What the Director said is the thing worth reading; the rest is context.</summary>
    public Color TextColor => Speaker switch
    {
        TranscriptSpeaker.Director => Theme.Text,
        TranscriptSpeaker.You => Theme.Text,
        TranscriptSpeaker.Problem => Theme.Alarm,
        _ => Theme.TextDim
    };

    public string Timestamp => AtLocal.ToString("HH:mm:ss");
}
