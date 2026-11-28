using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

/// <summary>What goes into an issue report: one chat's request, its evidence and the steps the bot took.</summary>
/// <param name="BotName">The bot that did the work, e.g. "Website Tester".</param>
/// <param name="ChatTitle">The chat's title in PersonaBot.</param>
/// <param name="MachineName">The Linux computer it worked on, if known.</param>
/// <param name="Transcript">The chat as the person saw it.</param>
/// <param name="Recordings">The screenshots and recordings made in this chat, in any order.</param>
/// <param name="Created">When the report is made.</param>
public sealed record IssueReportInput(
    string BotName, string ChatTitle, string? MachineName, IReadOnlyList<TranscriptEntry> Transcript, IReadOnlyList<Recording> Recordings, DateTimeOffset Created);

/// <summary>The files an export wrote.</summary>
public sealed record IssueReportFiles(string Folder, string Html, string Markdown, string Transcript, int Findings);

/// <summary>
/// An issue report for one chat (RECORDINGS.md §7): what the person asked, each screenshot and recording
/// as a numbered finding (who, when, why and what it shows), the bot's last word, and the steps it took.
/// It is written to a folder of its own:
/// <list type="bullet">
/// <item><c>report.html</c>: one self-contained page to attach to a ticket or email. Images are embedded,
/// and each recording plays in the page.</item>
/// <item><c>report.md</c> and <c>images/</c>: for trackers that take Markdown, with key frames from each recording.</item>
/// <item><c>transcript.txt</c>: the whole chat as text.</item>
/// </list>
/// </summary>
public static class IssueReport
{
    /// <summary>Key frames shown for each recording in the Markdown report.</summary>
    public const int KeyFrames = 6;

    /// <summary>The most frames of one recording that play in the HTML page; longer ones are sampled evenly.</summary>
    public const int MaxPlayerFrames = 60;

    /// <summary>The width player frames are scaled down to, to keep the page a reasonable size.</summary>
    public const int PlayerWidth = 960;

    /// <summary>The transcript roles that are steps: what the person said, what the bot said, and errors.</summary>
    private static readonly HashSet<string> StepRoles = new(StringComparer.Ordinal) { "You", "PersonaBot", "Error" };

    /// <summary>Writes the report into a new folder under <paramref name="parent"/> and returns its files.</summary>
    public static IssueReportFiles Write(IssueReportInput input, string parent)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(parent);
        Trace.WriteLine($"IssueReport.Write enter: bot={input.BotName}, chat='{input.ChatTitle}', {input.Recordings.Count} recording(s), {input.Transcript.Count} transcript entries");
        var folder = UniqueFolder(parent, FolderName(input));
        var images = Path.Combine(folder, "images");
        Directory.CreateDirectory(images);
        var findings = Findings(input);
        var markdownImages = CopyMarkdownImages(findings, images);
        var html = Path.Combine(folder, "report.html");
        File.WriteAllText(html, BuildHtml(input, findings), new UTF8Encoding(false));
        var markdown = Path.Combine(folder, "report.md");
        File.WriteAllText(markdown, BuildMarkdown(input, findings, markdownImages), new UTF8Encoding(false));
        var transcript = Path.Combine(folder, "transcript.txt");
        File.WriteAllText(transcript, BuildTranscript(input), new UTF8Encoding(false));
        Trace.WriteLine($"IssueReport.Write exit: {folder}, {findings.Count} finding(s), report.html {new FileInfo(html).Length / 1024} KB");
        return new IssueReportFiles(folder, html, markdown, transcript, findings.Count);
    }

    /// <summary>The report's folder name: who, and when, safe for any file system.</summary>
    public static string FolderName(IssueReportInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var name = $"PersonaBot report - {input.BotName} - {input.Created.ToLocalTime():yyyy-MM-dd HHmm}";
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        return new string(name.Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim().TrimEnd('.');
    }

    /// <summary>The finished recordings with frames on disk, oldest first, numbered from 1.</summary>
    public static IReadOnlyList<(int Number, Recording Recording, IReadOnlyList<(int Index, TimeSpan Offset)> Frames)> Findings(IssueReportInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var number = 0;
        var result = new List<(int, Recording, IReadOnlyList<(int, TimeSpan)>)>();
        foreach (var recording in input.Recordings.OrderBy(r => r.StartedAt))
        {
            var frames = recording.Frames().Where(f => File.Exists(recording.FramePath(f.Index))).ToList();
            if (frames.Count == 0)
            {
                Trace.WriteLine($"IssueReport.Findings: skipping {recording.Id}, it has no frames on disk");
                continue;
            }
            result.Add((++number, recording, frames));
        }
        Trace.WriteLine($"IssueReport.Findings: {result.Count} of {input.Recordings.Count} recording(s) have frames");
        return result;
    }

    /// <summary>Evenly spaced picks from <paramref name="count"/> items, always including the first and last.</summary>
    public static IReadOnlyList<int> Spread(int count, int wanted)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (wanted < 1) throw new ArgumentOutOfRangeException(nameof(wanted));
        if (count <= wanted) return Enumerable.Range(0, count).ToList();
        if (wanted == 1) return [0];
        return Enumerable.Range(0, wanted).Select(i => (int)Math.Round(i * (count - 1) / (double)(wanted - 1))).Distinct().ToList();
    }

    private static Dictionary<string, List<(string File, TimeSpan Offset)>> CopyMarkdownImages(
        IReadOnlyList<(int Number, Recording Recording, IReadOnlyList<(int Index, TimeSpan Offset)> Frames)> findings, string images)
    {
        var copied = new Dictionary<string, List<(string, TimeSpan)>>();
        foreach (var (number, recording, frames) in findings)
        {
            var list = new List<(string, TimeSpan)>();
            IReadOnlyList<int> picks = recording.Kind == RecordingKind.Screenshot ? [0] : Spread(frames.Count, KeyFrames);
            foreach (var (pick, position) in picks.Select((p, i) => (p, i + 1)))
            {
                var name = recording.Kind == RecordingKind.Screenshot ? $"{number:D2}-screenshot.jpg" : $"{number:D2}-recording-{position}.jpg";
                File.Copy(recording.FramePath(frames[pick].Index), Path.Combine(images, name), overwrite: true);
                list.Add(("images/" + name, frames[pick].Offset));
            }
            copied[recording.Id] = list;
        }
        Trace.WriteLine($"IssueReport.CopyMarkdownImages: {copied.Values.Sum(l => l.Count)} image(s) for {copied.Count} finding(s) into {images}");
        return copied;
    }

    private static string BuildMarkdown(IssueReportInput input,
        IReadOnlyList<(int Number, Recording Recording, IReadOnlyList<(int Index, TimeSpan Offset)> Frames)> findings,
        Dictionary<string, List<(string File, TimeSpan Offset)>> images)
    {
        var md = new StringBuilder();
        md.AppendLine($"# {Md(input.ChatTitle)}").AppendLine();
        md.AppendLine($"**{Md(input.BotName)}** · PersonaBot · {When(input.Created)}" + (input.MachineName is { } machine ? " · " + Loc.Format("on {0}", Md(machine)) : "")).AppendLine();
        var asked = input.Transcript.Where(e => e.Role == "You").ToList();
        if (asked.Count > 0)
        {
            md.AppendLine("## " + Loc.Text("What was asked")).AppendLine();
            foreach (var entry in asked) md.AppendLine($"> {Md(entry.Text).Replace("\n", "\n> ")}").AppendLine();
        }
        md.AppendLine($"## {Loc.Text("Findings")} ({findings.Count})").AppendLine();
        if (findings.Count == 0) md.AppendLine(Loc.Text("No screenshots or recordings were made in this chat.")).AppendLine();
        foreach (var (number, recording, frames) in findings)
        {
            md.AppendLine($"### {number}. {Md(recording.Reason)}").AppendLine();
            md.AppendLine($"*{Md(MadeLine(recording, frames[^1].Offset))}*").AppendLine();
            if (recording.Summary is { } summary) md.AppendLine($"**{Loc.Text("What it shows:")}** {Md(summary)}").AppendLine();
            foreach (var (file, offset) in images[recording.Id])
                md.AppendLine(recording.Kind == RecordingKind.Screenshot
                    ? $"![{Loc.Format("Finding {0}", number)}]({file})"
                    : $"![{Loc.Format("Finding {0} at {1}", number, Clock(offset))}]({file}) *{Clock(offset)}*").AppendLine();
        }
        if (LastWord(input) is { } last)
        {
            md.AppendLine("## " + Loc.Format("{0}'s last word", Md(input.BotName))).AppendLine();
            md.AppendLine(Md(last.Text)).AppendLine();
        }
        md.AppendLine("## " + Loc.Text("Steps")).AppendLine();
        foreach (var entry in Steps(input)) md.AppendLine($"- `{entry.Time.ToLocalTime():HH:mm:ss}` **{Md(Speaker(input, entry))}:** {Md(OneLine(entry.Text))}");
        md.AppendLine().AppendLine("*" + Loc.Plural(ActionCount(input), "{0} action on the desktop. The whole chat is in transcript.txt.", "{0} actions on the desktop. The whole chat is in transcript.txt.") + "*");
        Trace.WriteLine($"IssueReport.BuildMarkdown: {findings.Count} finding(s), {asked.Count} request(s), {md.Length} chars");
        return md.ToString();
    }

    private static string BuildHtml(IssueReportInput input,
        IReadOnlyList<(int Number, Recording Recording, IReadOnlyList<(int Index, TimeSpan Offset)> Frames)> findings)
    {
        var h = new StringBuilder();
        h.AppendLine($"<!doctype html><html lang=\"{Loc.Language}\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        h.AppendLine($"<title>{Html(input.ChatTitle)} · {Html(input.BotName)}</title><style>{Css}</style></head><body><main>");
        h.AppendLine($"<header><p class=\"brand\">{Html(Loc.Text("PersonaBot report"))}</p><h1>{Html(input.ChatTitle)}</h1>");
        h.AppendLine($"<p class=\"meta\"><b>{Html(input.BotName)}</b> · {Html(When(input.Created))}" + (input.MachineName is { } machine ? " · " + Html(Loc.Format("on {0}", machine)) : "") + "</p></header>");
        var asked = input.Transcript.Where(e => e.Role == "You").ToList();
        if (asked.Count > 0)
        {
            h.AppendLine($"<section><h2>{Html(Loc.Text("What was asked"))}</h2>");
            foreach (var entry in asked) h.AppendLine($"<blockquote>{Paragraphs(entry.Text)}</blockquote>");
            h.AppendLine("</section>");
        }
        h.AppendLine($"<section><h2>{Html(Loc.Text("Findings"))} <span class=\"count\">{findings.Count}</span></h2>");
        if (findings.Count == 0) h.AppendLine($"<p class=\"empty\">{Html(Loc.Text("No screenshots or recordings were made in this chat."))}</p>");
        else
        {
            h.AppendLine("<ol class=\"index\">");
            foreach (var (number, recording, _) in findings) h.AppendLine($"<li><a href=\"#finding-{number}\">{Html(recording.Reason)}</a></li>");
            h.AppendLine("</ol>");
        }
        foreach (var (number, recording, frames) in findings)
        {
            var icon = recording.Kind == RecordingKind.Screenshot ? "📷" : "▶";
            h.AppendLine($"<article id=\"finding-{number}\"><h3><span class=\"number\">{number}</span>{Html(recording.Reason)}</h3>");
            h.AppendLine($"<p class=\"meta\">{icon} {Html(MadeLine(recording, frames[^1].Offset))}" + (recording.IsLive ? " · " + Html(Loc.Text("still recording when this report was made")) : "") + "</p>");
            if (recording.Summary is { } summary) h.AppendLine($"<p class=\"summary\"><b>{Html(Loc.Text("What it shows:"))}</b> {Html(summary)}</p>");
            if (recording.Kind == RecordingKind.Screenshot || frames.Count == 1)
                h.AppendLine($"<figure><img alt=\"{Html(Loc.Format("Finding {0}", number))}\" src=\"{DataUri(File.ReadAllBytes(recording.FramePath(frames[0].Index)))}\"></figure>");
            else
                h.AppendLine(Player(number, recording, frames));
            h.AppendLine("</article>");
        }
        h.AppendLine("</section>");
        if (LastWord(input) is { } last)
            h.AppendLine($"<section><h2>{Html(Loc.Format("{0}'s last word", input.BotName))}</h2><div class=\"last\">{Paragraphs(last.Text)}</div></section>");
        var counts = Loc.Plural(Steps(input).Count, "{0} message", "{0} messages") + " · " + Loc.Plural(ActionCount(input), "{0} action on the desktop", "{0} actions on the desktop");
        h.AppendLine($"<section><details><summary><h2>{Html(Loc.Text("Steps"))}</h2> <span class=\"meta\">{Html(counts)}</span></summary><ol class=\"steps\">");
        foreach (var entry in Steps(input))
            h.AppendLine($"<li class=\"{(entry.Role == "Error" ? "error" : entry.Role == "You" ? "you" : "bot")}\"><time>{entry.Time.ToLocalTime():HH:mm:ss}</time> <b>{Html(Speaker(input, entry))}</b> {Html(OneLine(entry.Text))}</li>");
        h.AppendLine("</ol></details></section>");
        h.AppendLine($"<footer>{Html(Loc.Text("Made with PersonaBot. Frames show the desktop as the person saw it, with the bots' marks and pointer."))}</footer>");
        h.AppendLine($"</main><script>{PlayerScript}</script></body></html>");
        Trace.WriteLine($"IssueReport.BuildHtml: {findings.Count} finding(s), {h.Length} chars");
        return h.ToString();
    }

    /// <summary>A recording that plays in the page: sampled frames, scaled down, with play/pause and a scrubber.</summary>
    private static string Player(int number, Recording recording, IReadOnlyList<(int Index, TimeSpan Offset)> frames)
    {
        var picks = Spread(frames.Count, MaxPlayerFrames);
        var sources = new List<string>();
        var times = new List<long>();
        foreach (var pick in picks)
        {
            var bytes = File.ReadAllBytes(recording.FramePath(frames[pick].Index));
            sources.Add(DataUri(Shrink(bytes)));
            times.Add((long)frames[pick].Offset.TotalMilliseconds);
        }
        var p = new StringBuilder();
        p.Append($"<figure class=\"player\" data-times=\"{string.Join(',', times.Select(t => t.ToString(CultureInfo.InvariantCulture)))}\">");
        p.Append($"<img alt=\"{Html(Loc.Format("Finding {0}", number))}\" src=\"{sources[0]}\">");
        foreach (var source in sources.Skip(1)) p.Append($"<img alt=\"\" hidden src=\"{source}\">");
        p.Append($"<div class=\"controls\"><button type=\"button\" data-play=\"▶ {Html(Loc.Text("Play"))}\" data-pause=\"❚❚ {Html(Loc.Text("Pause"))}\">▶ {Html(Loc.Text("Play"))}</button><input type=\"range\" min=\"0\" max=\"{sources.Count - 1}\" value=\"0\" aria-label=\"{Html(Loc.Text("Position"))}\"><span class=\"time\">0:00 / {Clock(frames[^1].Offset)}</span></div>");
        if (frames.Count > picks.Count) p.Append($"<figcaption>{Html(Loc.Format("{0} of {1} frames, sampled evenly. The full recording is in PersonaBot.", picks.Count, frames.Count))}</figcaption>");
        p.Append("</figure>");
        Trace.WriteLine($"IssueReport.Player: finding {number} ({recording.Id}) plays {picks.Count} of {frames.Count} frames, {p.Length} chars");
        return p.ToString();
    }

    /// <summary>A frame scaled down to <see cref="PlayerWidth"/>, or as it was if it is already that small or doesn't decode.</summary>
    private static byte[] Shrink(byte[] jpeg)
    {
        try
        {
            using var bitmap = SkiaImages.Decode(jpeg);
            if (bitmap.Width <= PlayerWidth) return jpeg;
            using var small = SkiaImages.Resize(bitmap, PlayerWidth, Math.Max(1, (int)Math.Round(bitmap.Height * (double)PlayerWidth / bitmap.Width)));
            return SkiaImages.EncodeJpeg(small, 70);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException)
        {
            Trace.WriteLine($"IssueReport.Shrink: kept the frame as it was: {ex.Message}");
            return jpeg;
        }
    }

    private static string BuildTranscript(IssueReportInput input)
    {
        var text = new StringBuilder();
        text.AppendLine($"{input.ChatTitle} · {input.BotName} · {input.Created.ToLocalTime():yyyy-MM-dd HH:mm}").AppendLine();
        foreach (var entry in input.Transcript) text.AppendLine($"[{entry.Time.ToLocalTime():HH:mm:ss}] {entry.Role}: {entry.Text}").AppendLine();
        return text.ToString();
    }

    private static List<TranscriptEntry> Steps(IssueReportInput input) => input.Transcript.Where(e => StepRoles.Contains(e.Role)).ToList();

    /// <summary>The bot's last message, unless it is PersonaBot's own pause note.</summary>
    private static TranscriptEntry? LastWord(IssueReportInput input) =>
        input.Transcript.LastOrDefault(e => e.Role == "PersonaBot" && !TestingChat.IsTurnLimitNote(e.Text));

    private static int ActionCount(IssueReportInput input) => input.Transcript.Count(e => e.Role == "Tool");

    private static string Speaker(IssueReportInput input, TranscriptEntry entry) => entry.Role switch
    {
        "PersonaBot" => input.BotName,
        "You" => Loc.Text("You"),
        "Error" => Loc.Text("Error"),
        _ => entry.Role
    };

    /// <summary>The report's date in the reader's language: "Friday 27 November 2026, 16:05".</summary>
    private static string When(DateTimeOffset created) => created.ToLocalTime().ToString("dddd d MMMM yyyy, HH:mm", Loc.Culture);

    /// <summary>Who made a finding and when: "Screenshot by Website Tester at 15:27:58". Recordings made by the person are saved under "You".</summary>
    private static string MadeLine(Recording recording, TimeSpan length)
    {
        var by = recording.MadeBy == "You" ? Loc.Text("You") : recording.MadeBy;
        return recording.Kind == RecordingKind.Screenshot
            ? Loc.Format("Screenshot by {0} at {1:HH:mm:ss}", by, recording.StartedAt.ToLocalTime())
            : Loc.Format("Recording, {0}, by {1} at {2:HH:mm:ss}", Clock(length), by, recording.StartedAt.ToLocalTime());
    }

    private static string OneLine(string text)
    {
        var line = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
        return line.Length > 600 ? line[..600] + "…" : line;
    }

    private static string Clock(TimeSpan time) => time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : time.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    private static string DataUri(byte[] jpeg) => "data:image/jpeg;base64," + Convert.ToBase64String(jpeg);

    private static string Html(string text) => WebUtility.HtmlEncode(text);

    private static string Paragraphs(string text) =>
        string.Join("", text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(p => $"<p>{Html(p.Trim()).Replace("\n", "<br>")}</p>"));

    /// <summary>Escapes the characters Markdown would read as formatting.</summary>
    public static string Md(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var md = new StringBuilder(text.Length);
        foreach (var c in text.Replace("\r\n", "\n"))
        {
            if (c is '\\' or '`' or '*' or '_' or '[' or ']' or '<' or '>' or '#' or '|') md.Append('\\');
            md.Append(c);
        }
        return md.ToString();
    }

    private const string Css = """
        :root{--bg:#f6f7f9;--card:#fff;--text:#1d2433;--muted:#5d6779;--line:#dfe3ea;--accent:#2563eb;--bad:#b4232f;--quote:#eef3ff}
        @media (prefers-color-scheme:dark){:root{--bg:#0b1220;--card:#121b2d;--text:#e6ebf5;--muted:#9aa6bd;--line:#26334d;--accent:#7aa2ff;--bad:#f87171;--quote:#16223a}}
        *{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:15px/1.55 system-ui,-apple-system,"Segoe UI",sans-serif}
        main{max-width:1040px;margin:0 auto;padding:32px 16px 48px}header{margin-bottom:24px}
        .brand{margin:0;color:var(--accent);font-weight:600;letter-spacing:.04em;text-transform:uppercase;font-size:12px}
        h1{margin:4px 0;font-size:28px;line-height:1.2}h2{font-size:19px;margin:0 0 12px;display:inline}h3{font-size:17px;margin:0 0 4px;display:flex;gap:10px;align-items:baseline}
        section{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:20px;margin:0 0 18px}section>h2{display:block}
        .meta{color:var(--muted);font-size:13px;margin:0 0 10px}.count{background:var(--accent);color:#fff;border-radius:999px;padding:1px 9px;font-size:13px;vertical-align:middle}
        blockquote{margin:0 0 10px;padding:10px 14px;background:var(--quote);border-left:3px solid var(--accent);border-radius:6px}blockquote p,.last p{margin:0 0 8px}blockquote p:last-child{margin:0}
        .index{margin:0 0 8px;padding-left:22px}.index a{color:var(--accent)}
        article{border-top:1px solid var(--line);padding-top:18px;margin-top:18px}
        .number{flex:none;background:var(--bad);color:#fff;border-radius:999px;min-width:26px;height:26px;display:inline-grid;place-items:center;font-size:13px}
        .summary{margin:0 0 10px}figure{margin:0}figure img{display:block;width:100%;height:auto;border-radius:8px;border:1px solid var(--line);background:#000}
        figcaption{color:var(--muted);font-size:12px;margin-top:6px}.controls{display:flex;gap:10px;align-items:center;margin-top:8px}
        .controls input{flex:1;min-width:0}.controls button{font:inherit;padding:5px 12px;border-radius:6px;border:1px solid var(--line);background:var(--card);color:var(--text);cursor:pointer}
        .time{font-variant-numeric:tabular-nums;color:var(--muted);font-size:13px}
        details summary{cursor:pointer;list-style-position:outside}.steps{margin:12px 0 0;padding-left:22px}.steps li{margin:3px 0}
        .steps time{color:var(--muted);font-variant-numeric:tabular-nums;font-size:13px}.steps .you b{color:var(--accent)}.steps .error{color:var(--bad)}
        .empty{color:var(--muted)}footer{color:var(--muted);font-size:12px;text-align:center}
        @media print{.controls{display:none}}
        """;

    /// <summary>Plays each recording at its recorded times; works without a server, from the file alone.</summary>
    private const string PlayerScript = """
        document.querySelectorAll('.player').forEach(function (player) {
          var times = player.dataset.times.split(',').map(Number);
          var images = player.querySelectorAll('img');
          var button = player.querySelector('button');
          var range = player.querySelector('input');
          var label = player.querySelector('.time');
          var position = 0, timer = null;
          function clock(ms) { var s = Math.floor(ms / 1000); return Math.floor(s / 60) + ':' + String(s % 60).padStart(2, '0'); }
          var total = clock(times[times.length - 1]);
          function show(index) {
            images[position].hidden = true;
            position = Math.max(0, Math.min(index, images.length - 1));
            images[position].hidden = false;
            range.value = position;
            label.textContent = clock(times[position]) + ' / ' + total;
          }
          function stop() { clearTimeout(timer); timer = null; button.textContent = button.dataset.play; }
          function next() {
            if (position >= images.length - 1) { stop(); return; }
            var wait = Math.max(40, times[position + 1] - times[position]);
            timer = setTimeout(function () { show(position + 1); next(); }, wait);
          }
          button.addEventListener('click', function () {
            if (timer) { stop(); return; }
            if (position >= images.length - 1) show(0);
            button.textContent = button.dataset.pause;
            next();
          });
          range.addEventListener('input', function () { stop(); show(Number(range.value)); });
        });
        """;

    private static string UniqueFolder(string parent, string name)
    {
        Directory.CreateDirectory(parent);
        var folder = Path.Combine(parent, name);
        for (var n = 2; Directory.Exists(folder); n++) folder = Path.Combine(parent, $"{name} ({n})");
        Directory.CreateDirectory(folder);
        Trace.WriteLine($"IssueReport.UniqueFolder: {folder}");
        return folder;
    }
}
