using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

// The VPS on a Director client (XADVPS.md §3): the phone watches the model's own computer and can
// take control of it. Relayed by the master like every director_* message (the prefix rule in
// DirectorProtocol), served on the device that has the VPS by VpsRemoteViewer, whether or not
// its Director is running. Dependency-free, like DirectorLiveProtocol.cs, so AndroidHelper can
// link it.

/// <summary>The director_vps_* message types.</summary>
public static class DirectorVpsMessageTypes
{
    /// <summary>What every type below starts with; inside the director_ family, so the master relays them.</summary>
    public const string TypePrefix = "director_vps_";

    /// <summary>Client to host: send me frames and state. Repeated as a keepalive.</summary>
    public const string Watch = "director_vps_watch";

    /// <summary>Client to host: stop sending.</summary>
    public const string Unwatch = "director_vps_unwatch";

    /// <summary>Host to client: the VPS's state, on watch and on every change.</summary>
    public const string State = "director_vps_state";

    /// <summary>Host to client, binary: one picture of the screen (the payload is the image).</summary>
    public const string Frame = "director_vps_frame";

    /// <summary>Client to host: take / give back / start / stop / reset.</summary>
    public const string Control = "director_vps_control";

    /// <summary>Client to host: pointer, wheel, typing or a key combination, while the client has control.</summary>
    public const string Input = "director_vps_input";

    /// <summary>
    /// Host to client, binary: a tenth of a second of the VPS's sound (a <see cref="DirectorVpsAudioBody"/>
    /// header, then raw 16-bit little-endian PCM), while the client's watch asks for sound.
    /// Silence is not sent.
    /// </summary>
    public const string Audio = "director_vps_audio";
}

/// <summary>Timings both ends agree on.</summary>
public static class DirectorVpsTimings
{
    /// <summary>How often a watching client repeats director_vps_watch.</summary>
    public const int WatchKeepaliveSeconds = 20;

    /// <summary>A watcher not heard from for this long stops being sent frames.</summary>
    public const int WatchTimeoutSeconds = 60;

    /// <summary>A client in control not heard from for this long has control given back, so the model is never stuck.</summary>
    public const int ControlTimeoutSeconds = 120;
}

/// <summary>Client to host: start (or keep) watching.</summary>
public sealed class DirectorVpsWatchBody
{
    /// <summary>The widest picture worth sending; the VPS is 1280 wide, so more than that changes nothing.</summary>
    [JsonPropertyName("maxWidth")]
    public int MaxWidth { get; set; } = 1280;

    /// <summary>What the client calls itself ("Pixel 9"), shown on the desk while it has control.</summary>
    [JsonPropertyName("clientName")]
    public string ClientName { get; set; } = string.Empty;

    /// <summary>
    /// The client wants the VPS's sound too (its speaker button is on). Carried on every watch, so
    /// a reconnect brings the sound back with the pictures.
    /// </summary>
    [JsonPropertyName("sound")]
    public bool Sound { get; set; }
}

/// <summary>The header of a director_vps_audio frame; the payload is the PCM.</summary>
public sealed class DirectorVpsAudioBody
{
    /// <summary>Counts every tenth of a second read, silent ones too: a jump is silence, not loss.</summary>
    [JsonPropertyName("seq")]
    public long Seq { get; set; }

    [JsonPropertyName("sampleRate")]
    public int SampleRate { get; set; } = 24000;

    [JsonPropertyName("channels")]
    public int Channels { get; set; } = 1;
}

/// <summary>Who has control of the VPS, in <see cref="DirectorVpsStateBody.Controller"/>.</summary>
public static class DirectorVpsController
{
    /// <summary>Nobody: the model may use it.</summary>
    public const string None = "none";

    /// <summary>Operator at the desk, in the Computer pane.</summary>
    public const string Desktop = "desktop";

    /// <summary>A Director client (see ControllerName / YouHaveControl).</summary>
    public const string Client = "client";
}

/// <summary>Host to client: the VPS's state.</summary>
public sealed class DirectorVpsStateBody
{
    /// <summary>False when this device has no VPS (no VirtualBox, no machine, or switched off in Settings).</summary>
    [JsonPropertyName("available")]
    public bool Available { get; set; }

    /// <summary>VirtualBox's state: "running", "poweroff", "restoring" ... empty when unknown.</summary>
    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("running")]
    public bool Running { get; set; }

    /// <summary>A chat's model is driving the VPS's screen.</summary>
    [JsonPropertyName("modelHasScreen")]
    public bool ModelHasScreen { get; set; }

    /// <summary>One of <see cref="DirectorVpsController"/>.</summary>
    [JsonPropertyName("controller")]
    public string Controller { get; set; } = DirectorVpsController.None;

    /// <summary>The client in control, by its own name, when Controller is "client".</summary>
    [JsonPropertyName("controllerName")]
    public string ControllerName { get; set; } = string.Empty;

    /// <summary>True on the copy sent to the client that has control.</summary>
    [JsonPropertyName("youHaveControl")]
    public bool YouHaveControl { get; set; }

    /// <summary>What a start / stop / reset is doing, while one runs; empty otherwise.</summary>
    [JsonPropertyName("busy")]
    public string Busy { get; set; } = string.Empty;

    /// <summary>The VPS's screen size, for mapping the client's pointer.</summary>
    [JsonPropertyName("screenWidth")]
    public int ScreenWidth { get; set; }

    [JsonPropertyName("screenHeight")]
    public int ScreenHeight { get; set; }

    /// <summary>Why the last control action failed, once; empty otherwise.</summary>
    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;
}

/// <summary>Host to client: the header of a director_vps_frame; the payload is the picture.</summary>
public sealed class DirectorVpsFrameBody
{
    [JsonPropertyName("seq")]
    public long Seq { get; set; }

    /// <summary>The picture's size, which may be smaller than the screen's.</summary>
    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    /// <summary>The screen the picture shows; pointer positions are in these pixels.</summary>
    [JsonPropertyName("screenWidth")]
    public int ScreenWidth { get; set; }

    [JsonPropertyName("screenHeight")]
    public int ScreenHeight { get; set; }

    [JsonPropertyName("mediaType")]
    public string MediaType { get; set; } = "image/jpeg";
}

/// <summary>What a director_vps_control asks for.</summary>
public static class DirectorVpsActions
{
    public const string Take = "take";
    public const string GiveBack = "give_back";
    public const string Start = "start";
    public const string Stop = "stop";
    public const string Reset = "reset";
}

/// <summary>Client to host: a control action.</summary>
public sealed class DirectorVpsControlBody
{
    /// <summary>One of <see cref="DirectorVpsActions"/>.</summary>
    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;
}

/// <summary>The kinds of director_vps_input.</summary>
public static class DirectorVpsInputKinds
{
    /// <summary>The pointer at (x, y) in screen pixels with these buttons held (1 left, 2 right, 4 middle).</summary>
    public const string Pointer = "pointer";

    /// <summary>The wheel at (x, y); positive notches scroll up.</summary>
    public const string Wheel = "wheel";

    /// <summary>Typed text, on the VPS's UK layout.</summary>
    public const string Text = "text";

    /// <summary>A key or combination: "enter", "ctrl+c", "shift+up".</summary>
    public const string Keys = "keys";
}

/// <summary>Client to host: input, applied only while the client has control.</summary>
public sealed class DirectorVpsInputBody
{
    /// <summary>One of <see cref="DirectorVpsInputKinds"/>.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("x")]
    public int X { get; set; }

    [JsonPropertyName("y")]
    public int Y { get; set; }

    [JsonPropertyName("buttons")]
    public int Buttons { get; set; }

    [JsonPropertyName("notches")]
    public int Notches { get; set; }

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    [JsonPropertyName("keys")]
    public string Keys { get; set; } = string.Empty;
}
