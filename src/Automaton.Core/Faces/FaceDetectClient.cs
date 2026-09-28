using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Services;

namespace Automaton.Core.Faces;

public sealed class FaceServerHealth
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }

    /// <summary>True once both models are loaded.</summary>
    [JsonPropertyName("ready")] public bool Ready { get; set; }

    [JsonPropertyName("loading")] public bool Loading { get; set; }
    [JsonPropertyName("error")] public string Error { get; set; } = string.Empty;
}

public sealed class FaceServerStatus
{
    [JsonPropertyName("ready")] public bool Ready { get; set; }
    [JsonPropertyName("loading")] public bool Loading { get; set; }
    [JsonPropertyName("error")] public string Error { get; set; } = string.Empty;
    [JsonPropertyName("cameraRunning")] public bool CameraRunning { get; set; }
    [JsonPropertyName("cameraIndex")] public int CameraIndex { get; set; }
    [JsonPropertyName("fps")] public double Fps { get; set; }
    [JsonPropertyName("frames")] public long Frames { get; set; }
    [JsonPropertyName("yoloDevice")] public string YoloDevice { get; set; } = string.Empty;
    [JsonPropertyName("faceDevice")] public string FaceDevice { get; set; } = string.Empty;
    [JsonPropertyName("threshold")] public double Threshold { get; set; }
    [JsonPropertyName("registered")] public int Registered { get; set; }
    [JsonPropertyName("database")] public string Database { get; set; } = string.Empty;
}

/// <summary>A person YOLO found: a whole body, not a face.</summary>
public sealed class FaceServerPerson
{
    [JsonPropertyName("box")] public int[] Box { get; set; } = [];
    [JsonPropertyName("confidence")] public double Confidence { get; set; }
}

/// <summary>A face InsightFace found, and who it was matched to.</summary>
public sealed class FaceServerFace
{
    [JsonPropertyName("box")] public int[] Box { get; set; } = [];
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("known")] public bool Known { get; set; }

    /// <summary>Cosine similarity to the closest registered person, named or not.</summary>
    [JsonPropertyName("similarity")] public double Similarity { get; set; }

    [JsonPropertyName("detectionScore")] public double DetectionScore { get; set; }
}

public sealed class FaceServerDetections
{
    [JsonPropertyName("cameraRunning")] public bool CameraRunning { get; set; }
    [JsonPropertyName("persons")] public List<FaceServerPerson> Persons { get; set; } = [];
    [JsonPropertyName("faces")] public List<FaceServerFace> Faces { get; set; } = [];

    /// <summary>When the frame was taken, server local time; null before any frame.</summary>
    [JsonPropertyName("time")] public string? Time { get; set; }

    [JsonPropertyName("inferenceMs")] public double InferenceMs { get; set; }
    [JsonPropertyName("frameSize")] public int[]? FrameSize { get; set; }
    [JsonPropertyName("peopleSeen")] public int PeopleSeen { get; set; }
    [JsonPropertyName("facesSeen")] public int FacesSeen { get; set; }
    [JsonPropertyName("identified")] public List<string> Identified { get; set; } = [];
    [JsonPropertyName("unknownFaces")] public int UnknownFaces { get; set; }
}

public sealed class FaceServerRegisteredPerson
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("source")] public string Source { get; set; } = string.Empty;
    [JsonPropertyName("registered")] public string? Registered { get; set; }
}

public sealed class FaceServerPeople
{
    [JsonPropertyName("people")] public List<FaceServerRegisteredPerson> People { get; set; } = [];
    [JsonPropertyName("database")] public string Database { get; set; } = string.Empty;
}

public sealed class FaceServerRegistration
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("faceWidth")] public int FaceWidth { get; set; }
    [JsonPropertyName("facesVisible")] public int FacesVisible { get; set; }
}

/// <summary>What the face server said when it refused: its "detail", or the HTTP status.</summary>
public sealed class FaceServerException : Exception
{
    public FaceServerException(string message, HttpStatusCode? status = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
    }

    public HttpStatusCode? Status { get; }
}

/// <summary>
/// Talks to the local face server (face_server.py). Every call names what failed: a server that
/// is not running, one still loading its models, and one that refused (no camera, no face to
/// register) each come back as a <see cref="FaceServerException"/> with the server's own words.
/// </summary>
public sealed class FaceDetectClient : IDisposable
{
    private readonly HttpClient _http;

    public FaceDetectClient(Uri baseAddress, TimeSpan? timeout = null)
    {
        if (baseAddress == null)
        {
            throw new ArgumentNullException(nameof(baseAddress));
        }

        // A one-off look opens the camera and waits for it to settle; the first frame after the
        // models load also warms the GPU (five seconds measured), so the default is generous.
        _http = new HttpClient { BaseAddress = baseAddress, Timeout = timeout ?? TimeSpan.FromSeconds(45) };
    }

    /// <summary>Null when nothing answers - the usual "not running", not an error.</summary>
    public async Task<FaceServerHealth?> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var shortWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            shortWait.CancelAfter(TimeSpan.FromSeconds(3));
            return await _http.GetFromJsonAsync<FaceServerHealth>("health", shortWait.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            AutomatonDebug.Log($"FaceDetectClient.GetHealthAsync: not answering ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    public Task<FaceServerStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        SendAsync<FaceServerStatus>(HttpMethod.Get, "status", null, cancellationToken);

    public Task<JsonElement> StartCameraAsync(int? index, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, "camera/start", new { index }, cancellationToken);

    public Task<JsonElement> StopCameraAsync(CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, "camera/stop", new { }, cancellationToken);

    public Task<FaceServerDetections> GetDetectionsAsync(CancellationToken cancellationToken = default) =>
        SendAsync<FaceServerDetections>(HttpMethod.Get, "detections", null, cancellationToken);

    /// <summary>Who is there now: the running camera's latest frame, or one frame taken and the camera closed again.</summary>
    public Task<FaceServerDetections> LookAsync(CancellationToken cancellationToken = default) =>
        SendAsync<FaceServerDetections>(HttpMethod.Post, "look", new { }, cancellationToken);

    public Task<FaceServerPeople> GetPeopleAsync(CancellationToken cancellationToken = default) =>
        SendAsync<FaceServerPeople>(HttpMethod.Get, "people", null, cancellationToken);

    /// <summary>Registers the largest face in view under <paramref name="name"/>.</summary>
    public Task<FaceServerRegistration> RegisterAsync(string name, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A name is required.", nameof(name));
        }

        return SendAsync<FaceServerRegistration>(HttpMethod.Post, "people", new { name = name.Trim() }, cancellationToken);
    }

    public Task<JsonElement> RemoveAsync(string name, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A name is required.", nameof(name));
        }

        return SendAsync<JsonElement>(HttpMethod.Delete, $"people/{Uri.EscapeDataString(name.Trim())}", null, cancellationToken);
    }

    public Task<JsonElement> RenameAsync(string name, string newName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(newName))
        {
            throw new ArgumentException("Both names are required.");
        }

        return SendAsync<JsonElement>(HttpMethod.Post, $"people/{Uri.EscapeDataString(name.Trim())}/rename", new { newName = newName.Trim() }, cancellationToken);
    }

    /// <summary>
    /// A plain picture of the room (no boxes): the running camera's latest frame, or one frame the
    /// server takes itself. Returns the JPEG and where it came from.
    /// </summary>
    public async Task<(byte[] Jpeg, string Source)> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendRawAsync(HttpMethod.Get, "snapshot.jpg", null, cancellationToken).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, "snapshot.jpg", cancellationToken).ConfigureAwait(false);
        var jpeg = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var source = response.Headers.TryGetValues("X-Snapshot-Source", out var values) ? values.FirstOrDefault() ?? "camera" : "camera";
        return (jpeg, source);
    }

    /// <summary>The latest annotated frame as JPEG, or null when there is none yet.</summary>
    public async Task<byte[]?> GetFrameAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendRawAsync(HttpMethod.Get, "frame.jpg", null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await ThrowIfFailedAsync(response, "frame.jpg", cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var response = await SendRawAsync(method, path, body, cancellationToken).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, path, cancellationToken).ConfigureAwait(false);
        var result = await response.Content.ReadFromJsonAsync<T>(cancellationToken).ConfigureAwait(false);
        return result ?? throw new FaceServerException($"The face server sent an empty answer to {path}.");
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null)
        {
            request.Content = JsonContent.Create(body);
        }

        try
        {
            return await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            AutomatonDebug.LogWarning($"FaceDetectClient: {method} {path} - not answering: {ex.Message}");
            throw new FaceServerException("The face server is not running. Start it on the Models page, Faces tab (or with face_detect action start_server).", null, ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            AutomatonDebug.LogWarning($"FaceDetectClient: {method} {path} - timed out after {_http.Timeout.TotalSeconds:0}s");
            throw new FaceServerException($"The face server did not answer {path} within {_http.Timeout.TotalSeconds:0} seconds.", null, ex);
        }
    }

    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var detail = text;
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.TryGetProperty("detail", out var value))
            {
                detail = value.ValueKind == JsonValueKind.String ? value.GetString() ?? text : value.ToString();
            }
        }
        catch (JsonException)
        {
            // Not JSON: the raw text is the best explanation there is.
        }

        AutomatonDebug.LogWarning($"FaceDetectClient: {path} refused with {(int)response.StatusCode}: {detail}");
        throw new FaceServerException(string.IsNullOrWhiteSpace(detail) ? $"The face server refused {path} ({(int)response.StatusCode})." : detail, response.StatusCode);
    }

    public void Dispose() => _http.Dispose();
}
