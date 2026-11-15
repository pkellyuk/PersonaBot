using System.Text.Json.Serialization;

namespace PersonaBot.Vision;

// Shared by the helper and the app (PersonaBot.Desktop links this file): one JSON line each way per frame.

/// <summary>
/// The app's side of a frame: it writes the BGRA pixels into the memory-mapped file <see cref="Map"/>, then sends
/// this as one JSON line. Pixels are tightly packed (stride = width × 4).
/// </summary>
public sealed record VisionRequest(long Id, string Map, int Width, int Height, bool Ui, bool Objects, int UiSize, float UiMinScore, float ObjectMinScore);

public sealed record VisionTag(string Kind, string Label, float Score, int X, int Y, int W, int H);

/// <summary>One JSON line back per request; the first line, with Id 0 and Ready, says the models are loaded and warm.</summary>
public sealed record VisionReply(long Id, bool Ready = false, string? Provider = null, double Ms = 0, string? Timings = null, List<VisionTag>? Tags = null, string? Error = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(VisionRequest))]
[JsonSerializable(typeof(VisionReply))]
public sealed partial class VisionJson : JsonSerializerContext;
