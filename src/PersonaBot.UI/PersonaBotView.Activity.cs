using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// The status line above the desktop: which persona has it and what it is doing, in about ten words
/// ("Accountant: I'm checking tax year 2026…"). TestingChat reports each step; see <see cref="ActivityText"/>.
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly TextBlock _activity = CreateActivityLine();
    private readonly TextBlock _miniChatActivity = CreateActivityLine();

    private static TextBlock CreateActivityLine() => new()
    {
        FontWeight = FontWeight.SemiBold,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
    };

    /// <summary>Follows a chat's activity: called once per chat, alongside its context usage.</summary>
    private void TrackActivity(TestingChat chat)
    {
        ArgumentNullException.ThrowIfNull(chat);
        Trace.WriteLine($"PersonaBotView.TrackActivity: following {_persona.Id}'s chat activity (run active={_run != null})");
        chat.ActivityChanged += text => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(chat, _chat)) ShowActivity(text); });
        ShowActivity(_run == null ? Loc.Text("Ready when you are.") : Loc.Text("Working…"));
    }

    /// <summary>Shows "Persona: text" in the persona's colour; the text is capped to about ten words.</summary>
    private void ShowActivity(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var capped = ActivityText.Cap(text);
        Trace.WriteLine($"PersonaBotView.ShowActivity: {_persona.Name}: {capped}");
        UpdateActivityLine(_activity, capped);
        UpdateActivityLine(_miniChatActivity, capped);
        ShowWorkingSpeech(text);
    }

    private void UpdateActivityLine(TextBlock line, string text)
    {
        line.Inlines =
        [
            new Run(_persona.Name + ": ") { Foreground = Brush(_persona.Colour) },
            new Run(text) { Foreground = Brush("#E6ECF7"), FontWeight = FontWeight.Normal }
        ];
        ToolTip.SetTip(line, Loc.Format("{0}: {1}", _persona.Name, text));
    }
}
