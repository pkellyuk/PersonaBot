using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

// Live voice on a Director client (LIVEVOICE.md §10i). The client streams its microphone up
// (director_live_audio) and plays what streams down (director_live_speech); the host runs turn
// taking, speech-to-text, the Director and speech, and interrupts by flushing the client's
// playback (director_live_flush). Dependency-free, like ConnectionTransport.cs, so AndroidHelper
// can link it (see AndroidHelper/AndroidHelper.csproj).

/// <summary>The audio formats of the live stream.</summary>
public static class DirectorLiveAudioFormats
{
    /// <summary>Microphone audio, client to host: 16-bit signed little-endian PCM, mono.</summary>
    public const int CaptureSampleRate = 16000;

    /// <summary>40 ms of microphone audio per director_live_audio frame.</summary>
    public const int CaptureFrameSamples = CaptureSampleRate / 25;

    /// <summary>Speech, host to client: 16-bit signed little-endian PCM, mono, at Kokoro's rate.</summary>
    public const int SpeechSampleRate = 24000;

    /// <summary>How often a client playing speech reports how far it has got.</summary>
    public const int PlayedReportIntervalMs = 100;

    /// <summary>With no report for this long, the host stops counting the client as playing.</summary>
    public const int PlayedReportTimeoutMs = 2000;
}

/// <summary>What echo cancellation the client applies before sending.</summary>
public static class DirectorLiveEcho
{
    /// <summary>The platform's own (Android's VOICE_COMMUNICATION capture path).</summary>
    public const string Platform = "platform";

    /// <summary>None: the client is on a headset, or has no echo canceller.</summary>
    public const string None = "none";
}

/// <summary>
/// Client to host: start a live conversation - with the Director, or with a chat on the host
/// (XADVPS.md §0f).
/// </summary>
public sealed class DirectorLiveStartBody
{
    /// <summary>A chat on the host (its thread id) to talk to. Empty: the main Director.</summary>
    [JsonPropertyName("chatId")]
    public string? ChatId { get; set; }

    /// <summary>With <see cref="ChatId"/>: talk to that chat's Director rather than to the chat's model.</summary>
    [JsonPropertyName("director")]
    public bool Director { get; set; }

    [JsonPropertyName("sampleRate")]
    public int SampleRate { get; set; } = DirectorLiveAudioFormats.CaptureSampleRate;

    [JsonPropertyName("echo")]
    public string Echo { get; set; } = DirectorLiveEcho.Platform;

    /// <summary>Where the client's sound comes out ("speaker", "bluetooth", "wired"...), for the status line and logs.</summary>
    [JsonPropertyName("route")]
    public string Route { get; set; } = string.Empty;
}

/// <summary>Host to client: the answer to director_live_start.</summary>
public sealed class DirectorLiveStartedBody
{
    [JsonPropertyName("accepted")]
    public bool Accepted { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("speechSampleRate")]
    public int SpeechSampleRate { get; set; } = DirectorLiveAudioFormats.SpeechSampleRate;
}

/// <summary>Either way: the live conversation is over.</summary>
public sealed class DirectorLiveStopBody
{
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;
}

/// <summary>Client to host, binary: <see cref="DirectorLiveAudioFormats.CaptureFrameSamples"/> of PCM16 after this header.</summary>
public sealed class DirectorLiveAudioBody
{
    /// <summary>Counts up from 0 per live conversation, so a gap (a dropped frame) shows in the log.</summary>
    [JsonPropertyName("seq")]
    public long Seq { get; set; }
}

/// <summary>Host to client, binary: one spoken sentence of PCM16 after this header.</summary>
public sealed class DirectorLiveSpeechBody
{
    /// <summary>The playback generation it belongs to; a client drops speech from an older one.</summary>
    [JsonPropertyName("generation")]
    public int Generation { get; set; }

    /// <summary>Where it starts in the generation's timeline, in samples at <see cref="SampleRate"/>.</summary>
    [JsonPropertyName("startSample")]
    public long StartSample { get; set; }

    [JsonPropertyName("sampleRate")]
    public int SampleRate { get; set; } = DirectorLiveAudioFormats.SpeechSampleRate;

    /// <summary>What it says, for logs; the transcript gets the whole reply from director_say.</summary>
    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}

/// <summary>Host to client: stop at once, drop everything queued, and start <see cref="Generation"/>.</summary>
public sealed class DirectorLiveFlushBody
{
    [JsonPropertyName("generation")]
    public int Generation { get; set; }
}

/// <summary>Client to host: how much of the generation's speech has left the speaker.</summary>
public sealed class DirectorLivePlayedBody
{
    [JsonPropertyName("generation")]
    public int Generation { get; set; }

    /// <summary>Samples at the speech rate played in this generation.</summary>
    [JsonPropertyName("played")]
    public long Played { get; set; }
}

/// <summary>Host to client: what the live conversation is doing, for the status line.</summary>
public sealed class DirectorLiveStateBody
{
    /// <summary>listening, hearing, thinking, speaking, starting or off.</summary>
    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("detail")]
    public string Detail { get; set; } = string.Empty;

    /// <summary>What the person is saying so far, while they say it.</summary>
    [JsonPropertyName("partial")]
    public string Partial { get; set; } = string.Empty;
}

/// <summary>Host to client: a finished turn, as heard, for the transcript.</summary>
public sealed class DirectorLiveHeardBody
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}
