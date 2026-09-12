using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Automaton.Core.Services.ComputerUse;
using Automaton.CuEval;

// Grid descent against direct coordinates, on the same targets, on this screen.
//
// Nothing here clicks: every mode resolves a point and the point is scored against a
// ground-truth box. So it can run over and over on a live desktop without changing it,
// and a bad answer costs nothing.

var options = EvalOptions.Parse(args);
if (options is null)
{
    return 1;
}

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("The eval drives Windows screen capture and OCR.");
    return 1;
}

var capture = new DesktopCaptureService();
var renderer = new GridOverlayRenderer();
var windows = new DesktopWindowService();

// The same window in front every run, or the targets move between runs and the
// numbers cannot be compared.
if (!string.IsNullOrWhiteSpace(options.Raise))
{
    var wanted = windows.Capture().Windows.FirstOrDefault(w => !w.IsAutomaton && w.Title.Contains(options.Raise, StringComparison.OrdinalIgnoreCase));
    Console.WriteLine(wanted is null
        ? $"No window matches \"{options.Raise}\"; running against the screen as it is."
        : $"Raising {wanted.Describe()}: {windows.BringToFront(wanted.Handle)}");
    Thread.Sleep(600);
}
var finder = new ScreenTextFinder(capture, windows);
var desktop = capture.GetVirtualDesktopBounds();

var file = JsonSerializer.Deserialize<EvalTargetFile>(File.ReadAllText(options.TargetsPath))
           ?? throw new InvalidOperationException($"No targets in {options.TargetsPath}.");

Console.WriteLine($"Desktop {desktop}; {file.Targets.Count} target(s); modes: {string.Join(", ", options.Modes)}; model: {options.ModelName}");

var results = new List<EvalResult>();

foreach (var target in file.Targets)
{
    var region = string.IsNullOrWhiteSpace(target.Region) ? desktop : ParseNamedRegion(target.Region, desktop);
    var truth = ResolveTruth(target, region);

    if (truth is null)
    {
        Console.WriteLine($"  {target.Name,-28} SKIPPED — ground truth not on screen");
        results.Add(new EvalResult { Target = target.Name, Mode = "-", Note = "truth not found" });
        continue;
    }

    foreach (var mode in options.Modes)
    {
        var client = BuildClient(options, truth.Value, region);
        var result = mode switch
        {
            "direct" => await Modes.DirectAsync(client, target, region, truth.Value, capture, renderer),
            "grid" => await Modes.GridAsync(client, target, region, truth.Value, capture, renderer, options.MaxSteps),
            _ => throw new ArgumentException($"Unknown mode '{mode}'. Use direct or grid.")
        };

        results.Add(result);
        Console.WriteLine($"  {target.Name,-28} {mode,-7} {(result.Hit ? "HIT " : "MISS")} {result.Calls} call(s) {result.Elapsed.TotalSeconds,5:0.0}s  {(result.Hit ? string.Empty : $"off by {result.MissBy:0}px")} {result.Note}");
    }
}

var report = Report.Build(results, $"Model {options.ModelName} at {options.Endpoint}; modes {string.Join(", ", options.Modes)}; up to {options.MaxSteps} descent steps.", desktop);
Console.WriteLine();
Console.WriteLine(report);

if (!string.IsNullOrWhiteSpace(options.ReportPath))
{
    File.WriteAllText(options.ReportPath, report);
    Console.WriteLine($"Written to {options.ReportPath}");
}

return 0;

// The truth box: OCR for text targets, a fixed rect otherwise.
ScreenRect? ResolveTruth(EvalTarget target, ScreenRect region)
{
    if (target.TruthRect is { Length: 4 } r)
    {
        return new ScreenRect(r[0], r[1], r[2], r[3]);
    }

    if (string.IsNullOrWhiteSpace(target.TruthText))
    {
        throw new ArgumentException($"Target '{target.Name}' needs truthText or truthRect.");
    }

    var search = finder.Find(target.TruthText, region);

    // One match only: two identical labels on screen means the question has two right
    // answers and the score would be a coin toss.
    return search.TotalMatches == 1 ? search.Targets[0].Bounds : null;
}

IModelClient BuildClient(EvalOptions options, ScreenRect truth, ScreenRect region)
{
    if (options.ModelName is "stub-oracle" or "stub-blind")
    {
        return new StubModelClient(options.ModelName == "stub-oracle", truth, region);
    }

    return new HttpModelClient(options.Endpoint, options.ModelName, options.ApiKey);
}

// The session's region vocabulary needs a live session, which this deliberately does
// not have. A target that wants a narrower frame gives it as four numbers.
static ScreenRect ParseNamedRegion(string name, ScreenRect desktop)
{
    if (name.Equals("screen", StringComparison.OrdinalIgnoreCase) || name.Equals("desktop", StringComparison.OrdinalIgnoreCase))
    {
        return desktop;
    }

    var parts = name.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (parts.Length == 4 && parts.All(p => int.TryParse(p, out _)))
    {
        var numbers = parts.Select(int.Parse).ToArray();
        return new ScreenRect(numbers[0], numbers[1], numbers[2], numbers[3]).ClampInside(desktop);
    }

    throw new ArgumentException($"Region \"{name}\" must be \"screen\" or four numbers \"x,y,width,height\".");
}

internal sealed record EvalOptions(
    string Endpoint,
    string ModelName,
    string? ApiKey,
    string TargetsPath,
    string? ReportPath,
    IReadOnlyList<string> Modes,
    int MaxSteps,
    string? Raise)
{
    public static EvalOptions? Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            var key = args[i][2..];
            var value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
            values[key] = value;
        }

        if (values.ContainsKey("help") || values.Count == 0)
        {
            Console.WriteLine("""
                Automaton.CuEval — grid descent against direct coordinates, scored on this screen.

                  --model <name>       Model id, or stub-oracle / stub-blind to test the harness itself.
                  --endpoint <url>     Chat-completions URL. Default https://api.deepseek.com/v1/chat/completions
                  --key-env <VAR>      Environment variable holding the API key. Default DEEPSEEK_API_KEY
                  --targets <path>     Targets JSON. Default targets.json beside the exe.
                  --report <path>      Write the markdown report here as well as to the console.
                  --modes <list>       direct,grid — default both.
                  --max-steps <n>      Grid descent steps allowed before giving up. Default 4.
                  --raise <title>      Bring this window to the front first, so runs are comparable.

                Nothing is ever clicked: each mode resolves a point, and the point is scored
                against a ground-truth box read by OCR. Set the screen up as you want it first.
                """);
            return null;
        }

        var keyEnv = values.GetValueOrDefault("key-env", "DEEPSEEK_API_KEY");

        return new EvalOptions(
            values.GetValueOrDefault("endpoint", "https://api.deepseek.com/v1/chat/completions"),
            values.GetValueOrDefault("model", "stub-oracle"),
            Environment.GetEnvironmentVariable(keyEnv),
            values.GetValueOrDefault("targets", Path.Combine(AppContext.BaseDirectory, "targets.json")),
            values.GetValueOrDefault("report", string.Empty) is { Length: > 0 } path ? path : null,
            values.GetValueOrDefault("modes", "direct,grid").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            int.TryParse(values.GetValueOrDefault("max-steps", "4"), out var steps) ? steps : 4,
            values.GetValueOrDefault("raise", string.Empty) is { Length: > 0 } raise ? raise : null);
    }
}
