using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PersonaBot;

/// <summary>
/// The short line above the desktop that says what the persona is doing ("I'm checking tax year 2026…").
/// It comes from the persona's own narration when it gives one (the prompt asks for a short first
/// sentence before acting), otherwise from the tool it is using. Always about ten words at most.
/// </summary>
public static class ActivityText
{
    public const int MaxWords = 10;

    private static readonly Regex Markdown = new(@"[*_`#>\[\]]|\(https?://[^)]*\)", RegexOptions.CultureInvariant);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);
    private static readonly Regex SentenceEnd = new(@"(?<=[.!?…:])\s", RegexOptions.CultureInvariant);

    /// <summary>The first sentence of a reply, capped at <see cref="MaxWords"/> words; null when there is no text.</summary>
    public static string? FromReply(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var firstLine = text.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(l => Markdown.Replace(l, "").Trim().Length > 0);
        if (firstLine == null) return null;
        var plain = Spaces.Replace(Markdown.Replace(firstLine, ""), " ").Trim().TrimStart('-', '•', ' ');
        var sentence = SentenceEnd.Split(plain)[0].Trim().TrimEnd(':');
        return sentence.Length == 0 ? null : Cap(sentence);
    }

    /// <summary>What a tool call looks like to someone watching, e.g. "Running: npm test" or "Clicking on the screen".</summary>
    public static string ForTool(string tool, string? arguments)
    {
        ArgumentNullException.ThrowIfNull(tool);
        string? Arg(string name)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
                return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
        var text = tool switch
        {
            "bash" => Loc.Format("Running: {0}", FirstLine(Arg("command"))),
            "read" => Loc.Format("Reading {0}", FileName(Arg("path"))),
            "write" => Loc.Format("Writing {0}", FileName(Arg("path"))),
            "cu_begin" => Arg("reason") is { Length: > 0 } reason ? reason : Loc.Text("Taking the desktop"),
            "cu_end" => Loc.Text("Handing back the desktop"),
            "cu_type" => Loc.Text("Typing on the desktop"),
            "cu_key" => Loc.Format("Pressing {0}", (Arg("keys") ?? Arg("key") ?? Loc.TextFor("pressing some keys", "keys"))),
            "cu_scroll" => Loc.Text("Scrolling"),
            "cu_mark" => Loc.Text("Pointing something out on the screen"),
            "cu_snapshot" => Loc.Text("Taking a screenshot for the timeline"),
            "cu_record" => Arg("action") == "stop" ? Loc.Text("Saving the screen recording") : Loc.Text("Recording the screen"),
            "cu_drag" => Loc.Text("Dragging on the screen"),
            "set_goals" => Loc.Text("Creating a goal for this chat"),
            "goal_check" => Loc.Text("Checking the goal's success criteria"),
            "goal_complete" => Loc.Text("Checking whether the goal is ready to complete"),
            "get_goals" or "goal_status" or "goal_journal" => Loc.Text("Reading this chat's goals"),
            "update_goals" or "delete_goals" => Loc.Text("Updating this chat's goals"),
            _ when tool.StartsWith("goal_", StringComparison.Ordinal) => Loc.Text("Updating goal progress"),
            "cu_move" => Loc.Text("Moving the pointer"),
            "cu_find" or "cu_find_text" => Arg("text") is { Length: > 0 } find ? Loc.Format("Looking for “{0}”", find) : Loc.Text("Looking for text on screen"),
            "cu_numbered" => Loc.Text("Clicking on the screen"),
            _ when tool.Contains("click", StringComparison.Ordinal) => Loc.Text("Clicking on the screen"),
            _ when tool.StartsWith("cu_", StringComparison.Ordinal) => Loc.Text("Looking at the screen"),
            _ => Loc.Format("Using {0}", tool)
        };
        return Cap(text);
    }

    /// <summary>Text cut to <see cref="MaxWords"/> words, with an ellipsis when cut.</summary>
    public static string Cap(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = Spaces.Replace(text, " ").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var capped = words.Length <= MaxWords ? string.Join(' ', words) : string.Join(' ', words.Take(MaxWords)).TrimEnd(',', ';', ':', '.') + "…";
        if (capped.Length > 90) capped = capped[..89].TrimEnd() + "…";
        Trace.WriteLine($"ActivityText.Cap: '{capped}'");
        return capped;
    }

    private static string FirstLine(string? text) => (text ?? "").Trim().Split('\n')[0].Trim() is { Length: > 0 } line ? line : Loc.Text("a command");

    private static string FileName(string? path) => string.IsNullOrWhiteSpace(path) ? Loc.Text("a file") : Path.GetFileName(path.TrimEnd('/')) is { Length: > 0 } name ? name : path;
}
