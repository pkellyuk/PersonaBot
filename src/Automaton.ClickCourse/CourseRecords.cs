using System.Text.Json.Serialization;

namespace Automaton.ClickCourse;

/// <summary>
/// One click, measured by the page that was clicked. The page knows exactly where its
/// own widgets are, so there is no OCR, no hand-measuring and no argument about where
/// the target was — which is what makes this the honest instrument for click accuracy.
/// </summary>
public sealed class ClickRecord
{
    [JsonPropertyName("run")] public string Run { get; set; } = string.Empty;

    [JsonPropertyName("stage")] public string Stage { get; set; } = string.Empty;

    /// <summary>What kind of obstacle it was — "16px icon", "22px row, dense".</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("prompt")] public string Prompt { get; set; } = string.Empty;

    /// <summary>1 for the first go at a stage. Only first attempts count towards the headline rate.</summary>
    [JsonPropertyName("attempt")] public int Attempt { get; set; }

    [JsonPropertyName("hit")] public bool Hit { get; set; }

    [JsonPropertyName("targetW")] public int TargetW { get; set; }

    [JsonPropertyName("targetH")] public int TargetH { get; set; }

    /// <summary>Offset from the target's centre in physical screen pixels, signed.</summary>
    [JsonPropertyName("dxPhysical")] public int Dx { get; set; }

    [JsonPropertyName("dyPhysical")] public int Dy { get; set; }

    /// <summary>How far outside the target's edge the click fell, physical px. Zero on a hit.</summary>
    [JsonPropertyName("outside")] public int Outside { get; set; }

    /// <summary>The widget the click actually reached: "Item 08", "board background".</summary>
    [JsonPropertyName("landedOn")] public string LandedOn { get; set; } = string.Empty;

    [JsonPropertyName("screenX")] public int ScreenX { get; set; }

    [JsonPropertyName("screenY")] public int ScreenY { get; set; }

    [JsonPropertyName("devicePixelRatio")] public double DevicePixelRatio { get; set; } = 1;

    [JsonPropertyName("secondsOnStage")] public double SecondsOnStage { get; set; }

    /// <summary>The target as the mouse meets it: CSS pixels times the display scale.</summary>
    [JsonPropertyName("targetWPhysical")] public int TargetWPhysical { get; set; }

    [JsonPropertyName("targetHPhysical")] public int TargetHPhysical { get; set; }

    /// <summary>
    /// The smaller physical side, which is what a miss is measured against. CSS size
    /// would be the wrong yardstick: on a 175% display a 16px icon is 28 real pixels
    /// wide, and it is real pixels the pointer has to land in.
    /// </summary>
    [JsonIgnore]
    public int SmallestSide => TargetWPhysical > 0 ? Math.Min(TargetWPhysical, TargetHPhysical) : Math.Min(TargetW, TargetH);
}

public sealed class StartRecord
{
    [JsonPropertyName("run")] public string Run { get; set; } = string.Empty;

    [JsonPropertyName("stages")] public int Stages { get; set; }

    [JsonPropertyName("devicePixelRatio")] public double DevicePixelRatio { get; set; } = 1;

    [JsonPropertyName("innerWidth")] public int InnerWidth { get; set; }

    [JsonPropertyName("innerHeight")] public int InnerHeight { get; set; }

    [JsonPropertyName("screenX")] public int ScreenX { get; set; }

    [JsonPropertyName("screenY")] public int ScreenY { get; set; }

    [JsonPropertyName("userAgent")] public string UserAgent { get; set; } = string.Empty;
}

public sealed class FinishRecord
{
    [JsonPropertyName("run")] public string Run { get; set; } = string.Empty;

    [JsonPropertyName("attempts")] public List<ClickRecord> Attempts { get; set; } = new();
}
