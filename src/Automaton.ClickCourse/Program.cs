using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Automaton.ClickCourse;

// A webpage of eighteen click targets that knows exactly where each of them is, and
// records where every click actually landed. Nothing else in the stack can tell us
// that: OCR ground truth is approximate and a screenshot cannot say whether the
// button took the click. Here the page is the judge.
//
//   dotnet run --project src/Automaton.ClickCourse
//
// then tell the agent: "run the click accuracy obstacle course in the browser".

var options = CourseOptions.Parse(args);
if (options is null)
{
    return 0;
}

var html = File.Exists(options.HtmlPath)
    ? File.ReadAllBytes(options.HtmlPath)
    : throw new FileNotFoundException($"Course page not found at {options.HtmlPath}.");

Directory.CreateDirectory(options.OutputDirectory);

var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
var jsonlPath = Path.Combine(options.OutputDirectory, $"click-course-{stamp}.jsonl");
var reportPath = options.ReportPath ?? Path.Combine(options.OutputDirectory, $"click-course-{stamp}.md");

var attempts = new List<ClickRecord>();
StartRecord? start = null;

// Every message carries the run it belongs to. An old tab left open on the same
// port is otherwise free to clear the log or end the run out from under a live one,
// which is exactly what happened the first time this was pointed at a real browser.
var currentRun = string.Empty;

var gate = new object();
var finished = new TaskCompletionSource();

using var host = new CourseHost(options.Port, Handle);
host.Start();

var url = $"http://127.0.0.1:{host.Port}/";
Console.WriteLine($"Click accuracy obstacle course serving at {url}");
Console.WriteLine($"Per-click log: {jsonlPath}");
Console.WriteLine($"Report on finish: {reportPath}");
Console.WriteLine();

if (options.Open)
{
    try
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
    catch (Exception e)
    {
        Console.WriteLine($"Could not open a browser ({e.Message}); open {url} yourself.");
    }
}

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    finished.TrySetResult();
};

Console.WriteLine("Waiting for the run. Ctrl+C writes the report early.");
await finished.Task;

WriteReport();
return 0;

void WriteReport()
{
    lock (gate)
    {
        if (attempts.Count == 0)
        {
            Console.WriteLine("No clicks were recorded, so no report was written.");
            return;
        }

        var report = CourseReport.Build(start, attempts, options.Label);
        File.WriteAllText(reportPath, report);
        Console.WriteLine();
        Console.WriteLine(report);
        Console.WriteLine($"Written to {reportPath}");
    }
}

(int Status, string ContentType, byte[] Body) Handle(string method, string path, string body)
{
    var route = path.Split('?')[0];

    if (method == "GET" && route is "/" or "/index.html" or "/course.html")
    {
        return (200, "text/html; charset=utf-8", options.Live && File.Exists(options.HtmlPath) ? File.ReadAllBytes(options.HtmlPath) : html);
    }

    // The report as it stands, so a run can be inspected without stopping the host.
    if (method == "GET" && route == "/api/report")
    {
        lock (gate)
        {
            return (200, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(CourseReport.Build(start, attempts, options.Label)));
        }
    }

    if (method == "POST" && route == "/api/start")
    {
        lock (gate)
        {
            var opening = JsonSerializer.Deserialize<StartRecord>(body);
            if (opening is null || string.IsNullOrEmpty(opening.Run))
            {
                Console.WriteLine("Ignored a start with no run id.");
                return (204, "text/plain", Array.Empty<byte>());
            }

            // A second page opening on the same port mid-run would otherwise wipe
            // the clicks already gathered. First run in wins; the rest are told to
            // go away and their clicks are dropped.
            if (attempts.Count > 0 && opening.Run != currentRun)
            {
                Console.WriteLine($"Ignored a second page opening the course ({opening.Run}) while run {currentRun} is in progress.");
                return (409, "text/plain", Encoding.UTF8.GetBytes("a run is already in progress"));
            }

            start = opening;
            currentRun = opening.Run;
            attempts.Clear();
            Console.WriteLine($"Run {start.Run} started — {start.Stages} stages, viewport {start.InnerWidth}x{start.InnerHeight}, dpr {start.DevicePixelRatio}.");

            if (start.InnerWidth is > 0 and < 1280)
            {
                Console.WriteLine("  Viewport is narrower than the 1280px board; widen the window or the right-hand targets are off screen.");
            }
        }

        return (204, "text/plain", Array.Empty<byte>());
    }

    if (method == "POST" && route == "/api/click")
    {
        var record = JsonSerializer.Deserialize<ClickRecord>(body);
        if (record is null)
        {
            return (204, "text/plain", Array.Empty<byte>());
        }

        lock (gate)
        {
            if (record.Run != currentRun)
            {
                Console.WriteLine($"  (ignored a click from run {record.Run}, which is not the run in progress)");
                return (204, "text/plain", Array.Empty<byte>());
            }

            attempts.Add(record);
            File.AppendAllText(jsonlPath, JsonSerializer.Serialize(record) + Environment.NewLine);
        }

        Console.WriteLine(record.Hit
            ? $"  {record.Stage,-14} {record.TargetW,3}x{record.TargetH,-3} try {record.Attempt}  HIT   offset {record.Dx:+0;-0;0},{record.Dy:+0;-0;0}px"
            : $"  {record.Stage,-14} {record.TargetW,3}x{record.TargetH,-3} try {record.Attempt}  MISS  offset {record.Dx:+0;-0;0},{record.Dy:+0;-0;0}px, {record.Outside}px out, on {record.LandedOn}");

        return (204, "text/plain", Array.Empty<byte>());
    }

    if (method == "POST" && route == "/api/finish")
    {
        lock (gate)
        {
            var ending = JsonSerializer.Deserialize<FinishRecord>(body);

            // Only the run that is actually being measured may end the host, and only
            // once it has something to show for itself.
            if (ending is null || ending.Run != currentRun || attempts.Count == 0)
            {
                Console.WriteLine($"Ignored a finish from run {ending?.Run ?? "(none)"} with {attempts.Count} click(s) recorded for run {currentRun}.");
                return (204, "text/plain", Array.Empty<byte>());
            }
        }

        Console.WriteLine();
        Console.WriteLine("Course finished.");
        finished.TrySetResult();
        return (204, "text/plain", Array.Empty<byte>());
    }

    if (options.Trace)
    {
        Console.WriteLine($"  ({method} {path} — not a course route)");
    }

    return (404, "text/plain", Encoding.UTF8.GetBytes("no"));
}

internal sealed record CourseOptions(int Port, bool Open, bool Live, bool Trace, string HtmlPath, string OutputDirectory, string? ReportPath, string Label)
{
    public static CourseOptions? Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            var key = args[i][2..];
            values[key] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
        }

        if (values.ContainsKey("help"))
        {
            Console.WriteLine("""
                Automaton.ClickCourse — a webpage of click targets that scores its own clicks.

                  --port <n>       Loopback port. Default 8791, 0 picks a free one.
                  --no-open        Do not launch a browser; open the printed URL yourself.
                  --out <dir>      Where the log and report go. Default the current directory.
                  --report <path>  Report path, overriding the default timestamped name.
                  --label <text>   A line in the report saying what was under test.
                  --html <path>    A different course page.
                  --live           Re-read the course page on every request, for editing it.
                  --trace          Print every request that is not a course route.

                Start it, then tell the agent to run the course in the browser. The page
                names one target at a time and records where each click landed; the host
                writes a per-click JSONL as it goes and a markdown report at the end.
                """);
            return null;
        }

        return new CourseOptions(
            int.TryParse(values.GetValueOrDefault("port", "8791"), out var port) ? port : 8791,
            !values.ContainsKey("no-open"),
            values.ContainsKey("live"),
            values.ContainsKey("trace"),
            values.GetValueOrDefault("html", Path.Combine(AppContext.BaseDirectory, "course.html")),
            values.GetValueOrDefault("out", Directory.GetCurrentDirectory()),
            values.GetValueOrDefault("report", string.Empty) is { Length: > 0 } r ? r : null,
            values.GetValueOrDefault("label", "Automaton computer use, click accuracy course."));
    }
}
