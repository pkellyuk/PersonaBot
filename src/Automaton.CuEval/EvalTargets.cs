using System.Text.Json.Serialization;
using Automaton.Core.Services.ComputerUse;

namespace Automaton.CuEval;

/// <summary>One thing on screen the model will be asked to point at.</summary>
public sealed class EvalTarget
{
    /// <summary>Short name for the report.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>How the target is described to the model. Never mentions where it is.</summary>
    [JsonPropertyName("describe")]
    public string Describe { get; set; } = string.Empty;

    /// <summary>
    /// Text whose box on screen is the ground truth, read by the same OCR the tools
    /// use. Free, exact, and it needs no hand-measuring — which is what makes a fixed
    /// eval set practical to keep.
    /// </summary>
    [JsonPropertyName("truthText")]
    public string? TruthText { get; set; }

    /// <summary>Ground truth as a fixed screen rect, for targets with no text: icons, canvases.</summary>
    [JsonPropertyName("truthRect")]
    public int[]? TruthRect { get; set; }

    /// <summary>Where to search for the truth text, and where the model is shown. Whole screen if omitted.</summary>
    [JsonPropertyName("region")]
    public string? Region { get; set; }

    /// <summary>
    /// How much slack a hit gets, in screen pixels around the truth box. Zero means the
    /// point must land inside the element itself, which is the only thing that actually
    /// clicks it.
    /// </summary>
    [JsonPropertyName("tolerance")]
    public int Tolerance { get; set; }
}

public sealed class EvalTargetFile
{
    [JsonPropertyName("targets")]
    public List<EvalTarget> Targets { get; set; } = new();
}

/// <summary>What one mode did on one target.</summary>
public sealed class EvalResult
{
    public string Target { get; set; } = string.Empty;

    public string Mode { get; set; } = string.Empty;

    public bool Hit { get; set; }

    /// <summary>Model calls it took. The number that decides whether a mode is worth it.</summary>
    public int Calls { get; set; }

    public TimeSpan Elapsed { get; set; }

    public int PromptTokens { get; set; }

    /// <summary>Distance from the truth box, 0 when inside it.</summary>
    public double MissBy { get; set; }

    public ScreenPoint? Point { get; set; }

    public ScreenRect Truth { get; set; }

    public string Note { get; set; } = string.Empty;
}
