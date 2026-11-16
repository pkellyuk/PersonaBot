using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Microsoft.Extensions.Logging;

namespace PersonaBot;

/// <summary>What the helper bot saw around the person's pointer: the text there, and the place it's in.</summary>
/// <param name="Text">The words read (OCR) around the pointer and in the window's top bar.</param>
/// <param name="Place">Where they are: a site ("halfords.com") or the window's title; null when it can't be told.</param>
/// <param name="Thumbnail">A tiny greyscale picture of the area, to tell whether it has changed.</param>
public sealed record ObserverLook(string Text, string? Place, byte[] Thumbnail);

/// <summary>The helper bot's remark: what it says, a question, and replies to click; null Say means say nothing.</summary>
public sealed record ObserverReply(string? Say, string? Question, IReadOnlyList<string> Options, string? Remember);

/// <summary>
/// Helpful mode's observer, the platform-neutral part: whether the screen around the pointer has changed enough to be
/// worth a remark, where the person is (the site, from the address bar, or the window title), the bot's memory of
/// places (what it saw them doing there, and past chats that mention it), and one short model call that turns it into
/// a friendly remark with a question and clickable replies. Only text goes to the model, never pictures, so it works
/// with any provider; and only when something has changed, at most about once a minute.
/// </summary>
public static partial class Observer
{
    /// <summary>The shortest and longest wait between looks, in seconds (random in between).</summary>
    public const int MinSeconds = 5, MaxSeconds = 30;

    /// <summary>The least time between remarks: the model is asked at most this often.</summary>
    public static readonly TimeSpan RemarkGap = TimeSpan.FromSeconds(60);

    /// <summary>The wait before the next look: random from <see cref="MinSeconds"/> to <see cref="MaxSeconds"/>.</summary>
    public static TimeSpan NextWait(Random random)
    {
        ArgumentNullException.ThrowIfNull(random);
        return TimeSpan.FromSeconds(random.Next(MinSeconds, MaxSeconds + 1));
    }

    /// <summary>How different two thumbnails are, 0 (the same) to 1; 1 when there's no earlier one to compare.</summary>
    public static double Difference(byte[]? before, byte[] now)
    {
        ArgumentNullException.ThrowIfNull(now);
        if (before == null || before.Length != now.Length || now.Length == 0) return 1;
        double sum = 0;
        for (var i = 0; i < now.Length; i++) sum += Math.Abs(before[i] - now[i]);
        return sum / now.Length / 255;
    }

    /// <summary>How much of <paramref name="now"/>'s words are new since <paramref name="before"/>, 0 to 1.</summary>
    public static double NewWords(string? before, string now)
    {
        ArgumentNullException.ThrowIfNull(now);
        var next = Words(now);
        if (next.Count == 0) return 0;
        var previous = Words(before ?? "");
        return next.Count(w => !previous.Contains(w)) / (double)next.Count;
    }

    private static HashSet<string> Words(string text) =>
        [.. WordPattern().Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(w => w.Length > 2)];

    /// <summary>
    /// Whether this look is worth asking the model about: a new place, or the area has visibly changed and most of
    /// its words are new (scrolling a page a little, or a blinking cursor, isn't).
    /// </summary>
    public static bool WorthARemark(ObserverLook? before, ObserverLook now)
    {
        ArgumentNullException.ThrowIfNull(now);
        if (now.Text.Length < 20) return false;
        if (before == null) return true;
        if (now.Place != null && !string.Equals(now.Place, before.Place, StringComparison.OrdinalIgnoreCase)) return true;
        return Difference(before.Thumbnail, now.Thumbnail) > 0.12 && NewWords(before.Text, now.Text) > 0.5;
    }

    /// <summary>
    /// Where the person is, from text read on screen: the first web address ("www.halfords.com/tyres" → "halfords.com"),
    /// else the window's title line; null when neither is there.
    /// </summary>
    public static string? Place(string topBar, string nearPointer)
    {
        ArgumentNullException.ThrowIfNull(topBar);
        ArgumentNullException.ThrowIfNull(nearPointer);
        foreach (var text in new[] { topBar, nearPointer })
        {
            var match = DomainPattern().Match(text);
            if (!match.Success) continue;
            var host = match.Groups[1].Value.ToLowerInvariant();
            if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
            return host;
        }
        var title = topBar.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Length >= 4 && l.Any(char.IsLetter));
        return title == null ? null : title.Length > 60 ? title[..60] : title;
    }

    /// <summary>The word to look a place up by in memory: the site's name ("halfords" for "halfords.co.uk").</summary>
    public static string Keyword(string place)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(place);
        if (DomainPattern().IsMatch(place))
        {
            var parts = place.Split('.');
            // The name before the suffix: halfords.com, halfords.co.uk, shop.halfords.com → halfords.
            var suffixes = new HashSet<string>(["com", "co", "uk", "org", "net", "io", "gov", "ac", "de", "fr", "ai", "app", "dev"]);
            var name = parts.Reverse().FirstOrDefault(p => !suffixes.Contains(p)) ?? parts[0];
            return name;
        }
        return place.Split(' ', '-', '—', '|').Select(w => w.Trim()).FirstOrDefault(w => w.Length >= 4) ?? place;
    }

    /// <summary>The messages for the model: who the bot is, what's on screen, what it remembers, and how to answer.</summary>
    public static List<Message> Prompt(string botName, ObserverLook look, IReadOnlyList<string> memories, DateTime now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(botName);
        ArgumentNullException.ThrowIfNull(look);
        ArgumentNullException.ThrowIfNull(memories);
        var system =
            $"You are {botName}, a friendly little helper bot hovering beside the person's mouse pointer on their computer. You glance at what's " +
            "around their pointer now and then and, only when you have something genuinely useful or kind to say, make a short remark. " +
            "Use what you remember: if they've been here before, mention what they did last time (\"Oh, you're back at Halfords! Last time you " +
            "were comparing Michelin tyres.\") and offer to help carry on. Otherwise offer one practical, specific bit of help with what they're " +
            "looking at. Keep 'say' to one or two short spoken sentences, warm and natural, never robotic; don't describe the screen back to them. " +
            "Then a short 'question', and 2 to 3 'options': short replies they can click (like \"Yes, carry on\", \"Show me the cheapest\"). " +
            "'remember' is one line for your memory of what they're doing here now (\"Comparing Michelin Pilot Sport 5 tyres, 225/45 R17, at Halfords\"). " +
            "If there's nothing worth saying (an empty desktop, a settings window, nothing new), answer with say null, but still fill 'remember' if " +
            "something is worth remembering. Never mention passwords, card numbers or other private details you see. " +
            "Answer only with JSON: {\"say\": string|null, \"question\": string|null, \"options\": [string], \"remember\": string|null}.";
        var user = new StringBuilder();
        user.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Now: {now:dddd d MMMM yyyy, HH:mm}."));
        user.AppendLine($"Where they are: {look.Place ?? "unknown"}.");
        user.AppendLine("What I remember about this place:");
        if (memories.Count == 0) user.AppendLine("- nothing yet (first time here)");
        foreach (var memory in memories.Take(6)) user.AppendLine("- " + memory);
        user.AppendLine("Text on screen around their pointer (read by OCR, so it may be rough):");
        user.AppendLine(look.Text.Length > 2500 ? look.Text[..2500] : look.Text);
        return
        [
            new Message { Id = Guid.NewGuid().ToString(), Role = "system", Content = system },
            new Message { Id = Guid.NewGuid().ToString(), Role = "user", Content = user.ToString() }
        ];
    }

    /// <summary>The model's answer as a remark; null when it isn't the JSON asked for.</summary>
    public static ObserverReply? Parse(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return null;
        var start = answer.IndexOf('{');
        var end = answer.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(answer[start..(end + 1)]);
            var root = doc.RootElement;
            string? Text(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()!.Trim() : null;
            var options = root.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array
                ? o.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(t => t.Length > 0)
                    .Select(t => t.Length > 50 ? t[..50] : t).Distinct().Take(3).ToList()
                : [];
            var say = Text("say");
            return new ObserverReply(say is { Length: > 300 } ? say[..300] : say, Text("question"), options, Text("remember"));
        }
        catch (JsonException ex)
        {
            Trace.TraceWarning($"Observer.Parse: not JSON: {ex.Message}");
            return null;
        }
    }

    /// <summary>Asks the person's AI provider for a remark on <paramref name="look"/> (one short call, no tools).</summary>
    public static async Task<ObserverReply?> AskAsync(Settings settings, string botName, ObserverLook look, IReadOnlyList<string> memories, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(look);
        ArgumentNullException.ThrowIfNull(memories);
        var watch = Stopwatch.StartNew();
        Trace.WriteLine($"Observer.AskAsync enter: {botName} at {look.Place ?? "?"}, {look.Text.Length} chars of screen text, {memories.Count} memories");
        var provider = new ProviderFactory(Logs, Http).CreateProvider("personabot-observer", settings.CreateProviderConfig());
        var response = await provider.GenerateResponseAsync(Prompt(botName, look, memories, DateTime.Now), new Dictionary<string, JsonSchema>(),
            settings.Model, maxTokens: settings.EffectiveOutputTokens, cancellationToken: token);
        var reply = Parse(response.Text);
        if (reply == null) Trace.TraceWarning($"Observer.AskAsync: not the JSON asked for ({response.Text?.Length ?? 0} chars): {(response.Text is { Length: > 300 } t ? t[..300] + "…" : response.Text)}");
        Trace.WriteLine($"Observer.AskAsync exit: {(reply == null ? "no usable answer" : reply.Say == null ? "nothing to say" : $"{reply.Say.Length}-char remark, {reply.Options.Count} option(s)")} in {watch.ElapsedMilliseconds} ms");
        return reply;
    }

    private static readonly ILoggerFactory Logs = LoggerFactory.Create(_ => { });
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    [GeneratedRegex(@"[a-z0-9']+")] private static partial Regex WordPattern();
    [GeneratedRegex(@"\b((?:www\.)?(?:[a-z0-9-]+\.)+(?:com|co\.uk|uk|org|net|io|gov|ai|app|dev|de|fr|eu|info|shop|store))\b", RegexOptions.IgnoreCase)]
    private static partial Regex DomainPattern();
}

/// <summary>
/// The helper bot's memory of places: what it saw the person doing at each (one line per remark), and past chats that
/// mention the place. Kept in PersonaBot's database, so it lasts between sessions.
/// </summary>
public sealed class ObserverMemory
{
    private readonly Automaton.Core.Services.ConfigDatabase _db;

    public ObserverMemory()
    {
        _db = PersonaBotDatabase.EnsureReady();
        _db.Execute(@"
            CREATE TABLE IF NOT EXISTS PersonaBotObservations (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                At TEXT NOT NULL,
                Place TEXT NOT NULL,
                Keyword TEXT NOT NULL,
                Summary TEXT NOT NULL
            )");
        _db.Execute("CREATE INDEX IF NOT EXISTS IX_PersonaBotObservations_Keyword ON PersonaBotObservations (Keyword, At)");
    }

    /// <summary>Remembers what the person was doing at <paramref name="place"/>.</summary>
    public void Remember(string place, string summary, DateTime at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(place);
        ArgumentException.ThrowIfNullOrWhiteSpace(summary);
        var keyword = Observer.Keyword(place).ToLowerInvariant();
        Trace.WriteLine($"ObserverMemory.Remember: {place} ({keyword}), {summary.Length} chars");
        _db.Execute("INSERT INTO PersonaBotObservations (At, Place, Keyword, Summary) VALUES (@At, @Place, @Keyword, @Summary)",
            ChatStore.P("@At", at.ToString("o", CultureInfo.InvariantCulture)), ChatStore.P("@Place", place),
            ChatStore.P("@Keyword", keyword), ChatStore.P("@Summary", summary.Length > 300 ? summary[..300] : summary));
    }

    /// <summary>
    /// What's remembered about <paramref name="place"/>, newest first: the bot's own notes, then snippets of past chats
    /// that mention it, each with when.
    /// </summary>
    public IReadOnlyList<string> Recall(string place, DateTime now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(place);
        var keyword = Observer.Keyword(place).ToLowerInvariant();
        var memories = new List<string>();
        foreach (var row in _db.Query("SELECT At, Summary FROM PersonaBotObservations WHERE Keyword = @Keyword ORDER BY At DESC LIMIT 4", ChatStore.P("@Keyword", keyword)))
        {
            var at = DateTime.Parse((string)row["At"]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            memories.Add($"{Ago(at, now)}: {row["Summary"]}");
        }
        if (keyword.Length >= 4)
        {
            // Past chats about it (a guide session at the site, a job done there), by the most recent mention.
            var rows = _db.Query(@"SELECT Text, Time FROM PersonaBotTranscript WHERE Role IN ('You', 'PersonaBot') AND LOWER(Text) LIKE @Like ORDER BY Time DESC LIMIT 3",
                ChatStore.P("@Like", "%" + keyword + "%"));
            foreach (var row in rows)
            {
                var text = (string)row["Text"]!;
                var at = row["Time"] is string time && DateTime.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : now;
                memories.Add($"{Ago(at, now)}, in a chat: \"{Snippet(text, keyword)}\"");
            }
        }
        Trace.WriteLine($"ObserverMemory.Recall: {place} ({keyword}): {memories.Count} memories");
        return memories;
    }

    /// <summary>"earlier today", "yesterday", "3 days ago", "on 2 Nov".</summary>
    public static string Ago(DateTime at, DateTime now)
    {
        var days = (now.Date - at.ToLocalTime().Date).Days;
        return days switch
        {
            <= 0 => "Earlier today",
            1 => "Yesterday",
            < 14 => $"{days} days ago",
            _ => "On " + at.ToLocalTime().ToString("d MMM", CultureInfo.InvariantCulture)
        };
    }

    private static string Snippet(string text, string keyword)
    {
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var at = flat.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
        var start = Math.Max(0, at - 90);
        var length = Math.Min(flat.Length - start, 200);
        return (start > 0 ? "…" : "") + flat.Substring(start, length) + (start + length < flat.Length ? "…" : "");
    }
}
