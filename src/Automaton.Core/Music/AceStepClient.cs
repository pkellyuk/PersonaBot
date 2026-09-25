using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Services;

namespace Automaton.Core.Music;

/// <summary>
/// What a request makes (MUSIC.md §4b). Cover and remix are the same ACE-Step task - its Gradio
/// "Remix" mode is <c>task_type: cover</c> - at different strengths: a cover keeps the source's
/// melody and structure, a remix treats it more loosely.
/// </summary>
public static class MusicModes
{
    public const string New = "new";
    public const string Cover = "cover";
    public const string Remix = "remix";

    public const double DefaultCoverStrength = 0.8;
    public const double DefaultRemixStrength = 0.45;

    public static readonly IReadOnlyList<string> All = [New, Cover, Remix];

    public static string Normalise(string? mode)
    {
        var value = (mode ?? string.Empty).Trim().ToLowerInvariant();
        return value is Cover or Remix ? value : New;
    }

    public static bool UsesSource(string? mode) => Normalise(mode) != New;

    public static double DefaultStrength(string? mode) =>
        Normalise(mode) == Remix ? DefaultRemixStrength : DefaultCoverStrength;
}

/// <summary>One song request, in Automaton's terms; <see cref="AceStepClient"/> maps it to the API.</summary>
public sealed class MusicRequest
{
    /// <summary>Style caption: genre, instruments, mood, voice.</summary>
    public string Prompt { get; init; } = string.Empty;

    /// <summary>Lyrics with [Verse]/[Chorus] tags; empty or "[Instrumental]" makes an instrumental.</summary>
    public string Lyrics { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;
    public double? DurationSeconds { get; init; }
    public int? Bpm { get; init; }
    public string Key { get; init; } = string.Empty;

    /// <summary>"4/4", "3/4", "6/8" or just the numerator; sent as the numerator the API expects.</summary>
    public string TimeSignature { get; init; } = string.Empty;

    /// <summary>ISO 639-1 code; empty leaves it to the server (and its LM when thinking).</summary>
    public string VocalLanguage { get; init; } = string.Empty;

    /// <summary>Null picks a random seed.</summary>
    public long? Seed { get; init; }

    public int Variations { get; init; } = 1;
    public bool Thinking { get; init; } = true;
    public int InferenceSteps { get; init; } = 8;
    public string Model { get; init; } = string.Empty;

    /// <summary>flac, mp3 or wav (see <see cref="Models.MusicConfig.AudioFormats"/>).</summary>
    public string AudioFormat { get; init; } = Models.MusicConfig.DefaultAudioFormat;

    /// <summary><see cref="MusicModes.New"/>, <see cref="MusicModes.Cover"/> or <see cref="MusicModes.Remix"/>.</summary>
    public string Mode { get; init; } = MusicModes.New;

    /// <summary>The song a cover or remix starts from; uploaded to the server with the request.</summary>
    public string SourceAudioPath { get; init; } = string.Empty;

    /// <summary>A readable name for the source, for the sidecar ("Night Drive", or a file name).</summary>
    public string SourceTitle { get; init; } = string.Empty;

    /// <summary>0..1, how closely a cover or remix follows the source; null uses the mode's default.</summary>
    public double? Strength { get; init; }

    public bool UsesSource => MusicModes.UsesSource(Mode);

    public double ResolveStrength() =>
        Math.Clamp(Strength ?? MusicModes.DefaultStrength(Mode), 0, 1);

    /// <summary>The chat that asked for it, recorded in the sidecar; empty for the Music page.</summary>
    public string SourceChat { get; init; } = string.Empty;

    public const int MinDurationSeconds = 10;
    public const int MaxDurationSeconds = 600;
    public const int MaxVariations = 4;

    public static bool IsInstrumentalLyrics(string? lyrics)
    {
        if (string.IsNullOrWhiteSpace(lyrics))
        {
            return true;
        }

        var clean = lyrics.Trim().ToLowerInvariant();
        return clean is "[inst]" or "[instrumental]";
    }
}

public enum MusicJobState
{
    Running,
    Succeeded,
    Failed,

    /// <summary>The server has no record of the job - it restarted since the job was queued.</summary>
    Lost
}

/// <summary>What one <c>/query_result</c> said about a job.</summary>
public sealed class MusicJobStatus
{
    public MusicJobState State { get; init; }

    /// <summary>0..1 when the server reports it.</summary>
    public double? Progress { get; init; }

    public string Stage { get; init; } = string.Empty;
    public string ProgressText { get; init; } = string.Empty;
    public string Error { get; init; } = string.Empty;

    /// <summary>The <c>/v1/audio?path=...</c> URLs of the finished files.</summary>
    public IReadOnlyList<string> Files { get; init; } = [];

    public MusicSongMetas Metas { get; init; } = new();
}

/// <summary>What the server decided about a finished song (the LM fills what the request left open).</summary>
public sealed class MusicSongMetas
{
    public int? Bpm { get; init; }
    public double? DurationSeconds { get; init; }
    public string Key { get; init; } = string.Empty;
    public string TimeSignature { get; init; } = string.Empty;
    public string Genres { get; init; } = string.Empty;
    public string Prompt { get; init; } = string.Empty;
    public string Lyrics { get; init; } = string.Empty;
}

public sealed class MusicServerHealth
{
    public bool Ok { get; init; }
    public bool ModelsInitialized { get; init; }
    public string LoadedModel { get; init; } = string.Empty;
}

/// <summary>
/// The server answered, but with an error that asking again will not fix (a bad request, a
/// refused key). Connection failures surface as <see cref="HttpRequestException"/> or
/// <see cref="IOException"/> instead, which callers retry.
/// </summary>
public sealed class MusicServerException : Exception
{
    public MusicServerException(string message, HttpStatusCode? statusCode = null)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode? StatusCode { get; }
}

/// <summary>
/// HTTP client for the ACE-Step 1.5 API server (docs/en/API.md in its repo). Every response is
/// wrapped as <c>{ data, code, error }</c>; <c>/query_result</c>'s <c>result</c> is itself a JSON
/// string. The server keeps jobs in memory, so a restart forgets them - and a forgotten job answers
/// "status 0, result []" for ever, which this client reports as <see cref="MusicJobState.Lost"/>.
/// </summary>
public sealed class AceStepClient : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly Uri _base;

    public AceStepClient(Uri baseUri, string? apiKey = null, HttpMessageHandler? handler = null)
    {
        _base = baseUri ?? throw new ArgumentNullException(nameof(baseUri));
        _http = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);

        // Downloads of long songs and first-use model loads can take a while; each call adds its
        // own shorter deadline where one makes sense.
        _http.Timeout = Timeout.InfiniteTimeSpan;
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        }

        AutomatonDebug.Log($"AceStepClient: constructed for {_base} (api key {(string.IsNullOrWhiteSpace(apiKey) ? "none" : "set")})");
    }

    public Uri BaseUri => _base;

    /// <summary>GET /health. Null when nothing answers; throws only on cancellation by the caller.</summary>
    public async Task<MusicServerHealth?> GetHealthAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"AceStepClient.GetHealthAsync: Entry - {_base}");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(HealthTimeout);
            using var response = await _http.GetAsync(new Uri(_base, "health"), timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                AutomatonDebug.Log($"AceStepClient.GetHealthAsync: Exit - HTTP {(int)response.StatusCode}");
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var data = Unwrap(body, "health");
            var health = new MusicServerHealth
            {
                Ok = string.Equals(ReadString(data, "status"), "ok", StringComparison.OrdinalIgnoreCase),
                ModelsInitialized = ReadBool(data, "models_initialized"),
                LoadedModel = ReadString(data, "loaded_model")
            };
            AutomatonDebug.Log($"AceStepClient.GetHealthAsync: Exit - ok={health.Ok}, models={health.ModelsInitialized}, model={health.LoadedModel}");
            return health;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or MusicServerException or JsonException)
        {
            AutomatonDebug.Log($"AceStepClient.GetHealthAsync: Exit - not answering ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    /// <summary>POST /release_task. Returns the task id.</summary>
    public async Task<string> SubmitAsync(MusicRequest request, CancellationToken cancellationToken)
    {
        if (request == null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        var payload = BuildReleasePayload(request);
        AutomatonDebug.Log($"AceStepClient.SubmitAsync: Entry - mode={MusicModes.Normalise(request.Mode)}, prompt='{Clip(request.Prompt)}', instrumental={MusicRequest.IsInstrumentalLyrics(request.Lyrics)}, duration={request.DurationSeconds?.ToString(CultureInfo.InvariantCulture) ?? "auto"}, variations={request.Variations}, thinking={request.Thinking}{(request.UsesSource ? $", source='{request.SourceAudioPath}', strength={request.ResolveStrength():0.00}" : string.Empty)}");

        JsonNode? data;
        if (request.UsesSource)
        {
            // The server refuses paths outside its own temp folder (release_task_audio_paths.py),
            // so the source travels as a multipart upload - which also works for a remote server.
            if (string.IsNullOrWhiteSpace(request.SourceAudioPath) || !File.Exists(request.SourceAudioPath))
            {
                throw new MusicServerException($"The song to {MusicModes.Normalise(request.Mode)} is not there: {request.SourceAudioPath}");
            }

            data = await PostAsync("release_task", () => BuildMultipart(payload, request.SourceAudioPath), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            data = await PostAsync("release_task", () => new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"), cancellationToken).ConfigureAwait(false);
        }

        var taskId = ReadString(data, "task_id");
        if (string.IsNullOrWhiteSpace(taskId))
        {
            throw new MusicServerException("The music server accepted the request but returned no task id.");
        }

        AutomatonDebug.Log($"AceStepClient.SubmitAsync: Exit - task {taskId}, queue position {ReadString(data, "queue_position")}");
        return taskId;
    }

    /// <summary>POST /query_result for one job.</summary>
    public async Task<MusicJobStatus> QueryAsync(string taskId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            throw new ArgumentException("A task id is required.", nameof(taskId));
        }

        var payload = new JsonObject { ["task_id_list"] = new JsonArray(taskId) };
        var data = await PostAsync("query_result", () => new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"), cancellationToken).ConfigureAwait(false);
        if (data is not JsonArray items)
        {
            throw new MusicServerException("The music server's /query_result answer had no job list.");
        }

        var item = items.OfType<JsonObject>().FirstOrDefault(i => string.Equals(ReadString(i, "task_id"), taskId, StringComparison.Ordinal))
            ?? items.OfType<JsonObject>().FirstOrDefault();
        if (item == null)
        {
            AutomatonDebug.LogWarning($"AceStepClient.QueryAsync: no entry for task {taskId}; treating it as lost");
            return new MusicJobStatus { State = MusicJobState.Lost };
        }

        var status = ParseJobStatus(item);
        AutomatonDebug.Log($"AceStepClient.QueryAsync: task {taskId} -> {status.State}, progress={status.Progress?.ToString("0.00", CultureInfo.InvariantCulture) ?? "-"}, stage='{status.Stage}', files={status.Files.Count}{(status.Error.Length > 0 ? $", error='{Clip(status.Error)}'" : string.Empty)}");
        return status;
    }

    /// <summary>Downloads one finished file (a <c>/v1/audio?path=</c> URL from the job) to <paramref name="destination"/>.</summary>
    public async Task DownloadAsync(string fileUrl, string destination, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fileUrl))
        {
            throw new ArgumentException("A file URL is required.", nameof(fileUrl));
        }

        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new ArgumentException("A destination is required.", nameof(destination));
        }

        var uri = ResolveFileUri(fileUrl);
        AutomatonDebug.Log($"AceStepClient.DownloadAsync: Entry - {uri} -> {destination}");
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await ThrowForStatusAsync(response, "download", cancellationToken).ConfigureAwait(false);

        var partial = destination + ".part";
        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            }

            File.Move(partial, destination, overwrite: true);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }

        AutomatonDebug.Log($"AceStepClient.DownloadAsync: Exit - {new FileInfo(destination).Length} bytes");
    }

    /// <summary>The absolute address of a result's <c>file</c> value, kept under the configured base.</summary>
    public Uri ResolveFileUri(string fileUrl)
    {
        if (Uri.TryCreate(fileUrl, UriKind.Absolute, out var absolute) &&
            (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
        {
            return absolute;
        }

        // "/v1/audio?path=..." is relative to the server root; resolving it without the leading
        // slash keeps any path prefix on the configured base (a reverse proxy at /ace/).
        return new Uri(_base, fileUrl.TrimStart('/'));
    }

    internal static JsonObject BuildReleasePayload(MusicRequest request)
    {
        var instrumental = MusicRequest.IsInstrumentalLyrics(request.Lyrics);
        var payload = new JsonObject
        {
            ["prompt"] = request.Prompt.Trim(),
            ["lyrics"] = instrumental ? "[Instrumental]" : request.Lyrics.Trim(),
            ["thinking"] = request.Thinking,
            ["batch_size"] = Math.Clamp(request.Variations, 1, MusicRequest.MaxVariations),
            ["inference_steps"] = Math.Clamp(request.InferenceSteps, 1, 200),
            ["audio_format"] = Models.MusicConfig.NormaliseAudioFormat(request.AudioFormat),
            ["use_random_seed"] = request.Seed == null
        };

        if (request.Seed != null)
        {
            payload["seed"] = request.Seed.Value;
        }

        if (request.UsesSource)
        {
            // A cover keeps the source's length, tempo, key and metre; setting them here would
            // fight the audio it is following.
            payload["task_type"] = "cover";
            payload["audio_cover_strength"] = request.ResolveStrength();
        }
        else
        {
            if (request.DurationSeconds != null)
            {
                payload["audio_duration"] = Math.Clamp(request.DurationSeconds.Value, MusicRequest.MinDurationSeconds, MusicRequest.MaxDurationSeconds);
            }

            if (request.Bpm != null)
            {
                payload["bpm"] = Math.Clamp(request.Bpm.Value, 30, 300);
            }

            if (!string.IsNullOrWhiteSpace(request.Key))
            {
                payload["key_scale"] = request.Key.Trim();
            }

            var timeSignature = NormaliseTimeSignature(request.TimeSignature);
            if (timeSignature.Length > 0)
            {
                payload["time_signature"] = timeSignature;
            }
        }

        if (!string.IsNullOrWhiteSpace(request.VocalLanguage))
        {
            payload["vocal_language"] = request.VocalLanguage.Trim().ToLowerInvariant();
        }
        else if (instrumental)
        {
            payload["vocal_language"] = "unknown";
        }

        if (!string.IsNullOrWhiteSpace(request.Model))
        {
            payload["model"] = request.Model.Trim();
        }

        return payload;
    }

    /// <summary>"4/4" -> "4", "6/8" -> "6"; the API takes the numerator (2, 3, 4 or 6).</summary>
    internal static string NormaliseTimeSignature(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var numerator = value.Trim().Split('/')[0].Trim();
        return numerator is "2" or "3" or "4" or "6" ? numerator : string.Empty;
    }

    internal static MusicJobStatus ParseJobStatus(JsonObject item)
    {
        var status = ReadInt(item, "status") ?? 0;
        var progressText = ReadString(item, "progress_text");
        var results = ParseResultList(ReadString(item, "result"));

        if (status == 0 && results.Count == 0)
        {
            // A queued job always has a store record, which yields a non-empty list; an empty one
            // means the server does not know the id at all (query_result_service.py, final else).
            return new MusicJobStatus { State = MusicJobState.Lost, ProgressText = progressText };
        }

        var first = results.FirstOrDefault() ?? new JsonObject();
        if (status == 2)
        {
            var error = ReadString(first, "error");
            return new MusicJobStatus
            {
                State = MusicJobState.Failed,
                Error = error.Length > 0 ? error : (progressText.Length > 0 ? progressText : "The music server reported the song as failed."),
                ProgressText = progressText
            };
        }

        if (status == 1)
        {
            var files = results
                .Select(r => ReadString(r, "file"))
                .Where(f => f.Length > 0)
                .ToList();
            return new MusicJobStatus
            {
                State = MusicJobState.Succeeded,
                Progress = 1,
                Files = files,
                Metas = ParseMetas(first),
                ProgressText = progressText
            };
        }

        return new MusicJobStatus
        {
            State = MusicJobState.Running,
            Progress = ReadDouble(first, "progress"),
            Stage = ReadString(first, "stage"),
            ProgressText = progressText
        };
    }

    private static List<JsonObject> ParseResultList(string resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson))
        {
            return [];
        }

        try
        {
            return JsonNode.Parse(resultJson) is JsonArray array
                ? array.OfType<JsonObject>().ToList()
                : [];
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogWarning($"AceStepClient.ParseResultList: result is not JSON ({ex.Message}): '{Clip(resultJson)}'");
            return [];
        }
    }

    private static MusicSongMetas ParseMetas(JsonObject result)
    {
        var metas = result["metas"] as JsonObject ?? new JsonObject();
        return new MusicSongMetas
        {
            Bpm = ReadInt(metas, "bpm"),
            DurationSeconds = ReadDouble(metas, "duration"),
            Key = ReadString(metas, "keyscale"),
            TimeSignature = ReadString(metas, "timesignature"),
            Genres = ReadString(metas, "genres"),
            Prompt = ReadString(result, "prompt"),
            Lyrics = ReadString(result, "lyrics")
        };
    }

    /// <summary>
    /// The request as multipart form fields plus the source file as <c>src_audio</c>. Values go as
    /// text; the server's parser reads "true"/"false" and numbers from strings.
    /// </summary>
    internal static MultipartFormDataContent BuildMultipart(JsonObject payload, string sourcePath)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, value) in payload)
        {
            if (value == null)
            {
                continue;
            }

            var text = value is JsonValue scalar && scalar.GetValueKind() == JsonValueKind.String
                ? scalar.GetValue<string>()
                : value.ToJsonString();
            form.Add(new StringContent(text, Encoding.UTF8), name);
        }

        var file = new StreamContent(File.OpenRead(sourcePath));
        file.Headers.ContentType = new MediaTypeHeaderValue(AudioMediaType(sourcePath));
        form.Add(file, "src_audio", Path.GetFileName(sourcePath));
        return form;
    }

    internal static string AudioMediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".wav" => "audio/wav",
        ".flac" => "audio/flac",
        ".ogg" or ".opus" => "audio/ogg",
        ".m4a" or ".aac" => "audio/aac",
        _ => "audio/mpeg"
    };

    private async Task<JsonNode?> PostAsync(string path, Func<HttpContent> createContent, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        using var content = createContent();
        HttpResponseMessage response;
        try
        {
            response = await _http.PostAsync(new Uri(_base, path), content, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Our own deadline, not the user's Stop: report it as the connection problem it is.
            throw new HttpRequestException($"The music server did not answer /{path} within {RequestTimeout.TotalSeconds:0}s.", ex);
        }

        using (response)
        {
            await ThrowForStatusAsync(response, path, timeout.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return Unwrap(body, path);
        }
    }

    private static async Task ThrowForStatusAsync(HttpResponseMessage response, string what, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var code = (int)response.StatusCode;
        var body = string.Empty;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            AutomatonDebug.Log($"AceStepClient.ThrowForStatusAsync: could not read the error body - {ex.Message}");
        }

        // A gateway or restarting server is a connection problem worth waiting out; anything
        // else is the server refusing this request.
        if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
        {
            throw new HttpRequestException($"The music server's /{what} answered HTTP {code} (it may be restarting).", null, response.StatusCode);
        }

        throw new MusicServerException($"The music server's /{what} answered HTTP {code}: {Clip(body, 400)}", response.StatusCode);
    }

    private static JsonNode? Unwrap(string body, string what)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new MusicServerException($"The music server's /{what} answer was not JSON: {ex.Message}");
        }

        if (root is not JsonObject envelope)
        {
            throw new MusicServerException($"The music server's /{what} answer was not a JSON object.");
        }

        var code = ReadInt(envelope, "code");
        var error = ReadString(envelope, "error");
        if ((code != null && code != 200) || error.Length > 0)
        {
            throw new MusicServerException($"The music server's /{what} reported an error{(code != null ? $" ({code})" : string.Empty)}: {(error.Length > 0 ? error : "no detail")}");
        }

        return envelope["data"];
    }

    private static string ReadString(JsonNode? node, string name)
    {
        if (node is not JsonObject obj || obj[name] is not JsonValue value)
        {
            return string.Empty;
        }

        return value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>() ?? string.Empty,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToJsonString(),
            _ => string.Empty
        };
    }

    private static int? ReadInt(JsonNode? node, string name)
    {
        var text = ReadString(node, name);
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
        {
            return whole;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real)
            ? (int)Math.Round(real)
            : null;
    }

    private static double? ReadDouble(JsonNode? node, string name)
    {
        var text = ReadString(node, name);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static bool ReadBool(JsonNode? node, string name) =>
        string.Equals(ReadString(node, name), "true", StringComparison.OrdinalIgnoreCase);

    private static string Clip(string? text, int max = 80)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var flat = text.Replace('\n', ' ').Replace('\r', ' ');
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AutomatonDebug.Log($"AceStepClient.TryDelete: could not remove {path} - {ex.Message}");
        }
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
