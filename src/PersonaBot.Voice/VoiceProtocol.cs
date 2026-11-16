using System.Text.Json.Serialization;

namespace PersonaBot.Voice;

// Shared by the helper and the app (PersonaBot.Desktop links this file): one JSON line per request or event.

/// <summary>
/// The app's side: one JSON line per request on the helper's stdin.
///   speak   — say <see cref="Text"/> in voice <see cref="Speaker"/> (Kokoro speaker id) with the
///             <see cref="Accent"/> ("gb" or "us") pronunciation, at <see cref="Speed"/>. It interrupts anything
///             being said. Events: level… then spoken.
///   stop    — stop speaking now (spoken follows for the interrupted request, with Stopped).
///   listen  — open the microphone and listen until the person stops talking (<see cref="SilenceSeconds"/> of
///             quiet after speech), <see cref="MaxSeconds"/> pass, or finish/cancel arrive. Stops any speech first.
///             Events: listening, level…, then heard with the words.
///   finish  — stop listening now and turn what was heard into words.
///   cancel  — stop listening and forget it (heard follows with Cancelled).
/// </summary>
public sealed record VoiceRequest(string Op, long Id = 0, string? Text = null, int Speaker = 0, string? Accent = null, float Speed = 1f,
    float MaxSeconds = 30f, float SilenceSeconds = 1.2f);

/// <summary>
/// The helper's side: one JSON line per event on its stdout.
///   ready     — first line: what it can do (Speak: a voice model is loaded; Hear: a speech model and a microphone).
///   level     — how loud (0–1) the speech being played or the microphone is, about 20 times a second.
///   listening — the microphone is open.
///   spoken    — request Id has been said (or Stopped, or Error).
///   heard     — request Id's words (or Cancelled, or Error, or empty Text when nothing was said).
/// </summary>
public sealed record VoiceEvent(string Event, long Id = 0, bool Speak = false, bool Hear = false, float Level = 0, string? Text = null,
    bool Stopped = false, bool Cancelled = false, string? Error = null, double Ms = 0);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(VoiceRequest))]
[JsonSerializable(typeof(VoiceEvent))]
public sealed partial class VoiceJson : JsonSerializerContext;
