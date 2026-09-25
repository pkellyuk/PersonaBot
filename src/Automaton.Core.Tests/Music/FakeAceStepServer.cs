using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Automaton.Core.Tests.Music;

/// <summary>
/// An in-process stand-in for the ACE-Step API (docs/en/API.md): answers /health, /release_task,
/// /query_result and /v1/audio from a script, and records what was asked. The <c>result</c> field
/// is a JSON string inside the envelope, exactly as the real server sends it.
/// </summary>
internal sealed class FakeAceStepServer : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _taskCounter;

    public bool Healthy { get; set; } = true;
    public bool ModelsInitialized { get; set; }

    /// <summary>Polls a task answers "running" before it succeeds.</summary>
    public int RunningPolls { get; set; } = 1;

    /// <summary>Answers for /query_result, consumed in order before the normal behaviour.</summary>
    public Queue<Func<string, HttpResponseMessage>> QueryOverrides { get; } = new();

    /// <summary>Answers for /v1/audio, consumed in order before the normal behaviour.</summary>
    public Queue<Func<HttpResponseMessage>> DownloadOverrides { get; } = new();

    /// <summary>Thrown by /query_result this many times (a dropped connection) before answering.</summary>
    public int QueryConnectionFailures { get; set; }

    public int FilesPerTask { get; set; } = 1;
    public string? FailWithError { get; set; }

    public List<JsonObject> Submissions { get; } = [];
    public List<string> QueriedTasks { get; } = [];
    public List<string> Downloads { get; } = [];
    public List<string?> AuthorizationHeaders { get; } = [];

    private readonly Dictionary<string, int> _polls = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AuthorizationHeaders.Add(request.Headers.Authorization?.ToString());
        var path = request.RequestUri!.AbsolutePath.TrimStart('/');

        if (path.EndsWith("health", StringComparison.Ordinal))
        {
            if (!Healthy)
            {
                throw new HttpRequestException("No connection could be made because the target machine actively refused it.");
            }

            return Envelope(new JsonObject
            {
                ["status"] = "ok",
                ["models_initialized"] = ModelsInitialized,
                ["loaded_model"] = "acestep-v15-turbo"
            });
        }

        if (path.EndsWith("release_task", StringComparison.Ordinal))
        {
            JsonObject payload;
            if (request.Content is MultipartFormDataContent form)
            {
                // A cover or remix: fields as text parts, the source as the src_audio file part.
                payload = new JsonObject();
                foreach (var part in form)
                {
                    var name = part.Headers.ContentDisposition?.Name?.Trim('"') ?? "";
                    if (part.Headers.ContentDisposition?.FileName != null)
                    {
                        var bytes = await part.ReadAsByteArrayAsync(cancellationToken);
                        payload[name] = $"<file {part.Headers.ContentDisposition.FileName.Trim('"')} {bytes.Length} bytes {part.Headers.ContentType}>";
                        continue;
                    }

                    payload[name] = await part.ReadAsStringAsync(cancellationToken);
                }
            }
            else
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                payload = (JsonObject)JsonNode.Parse(body)!;
            }

            string id;
            lock (_gate)
            {
                Submissions.Add(payload);
                id = $"task-{++_taskCounter}";
                _polls[id] = 0;
            }

            return Envelope(new JsonObject { ["task_id"] = id, ["status"] = "queued", ["queue_position"] = 1 });
        }

        if (path.EndsWith("query_result", StringComparison.Ordinal))
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var taskId = JsonNode.Parse(body)!["task_id_list"]![0]!.GetValue<string>();
            QueriedTasks.Add(taskId);

            if (QueryConnectionFailures > 0)
            {
                QueryConnectionFailures--;
                throw new IOException("Unable to read data from the transport connection: An existing connection was forcibly closed by the remote host.");
            }

            if (QueryOverrides.Count > 0)
            {
                return QueryOverrides.Dequeue()(taskId);
            }

            int polls;
            lock (_gate)
            {
                if (!_polls.ContainsKey(taskId))
                {
                    return Lost(taskId);
                }

                polls = ++_polls[taskId];
            }

            if (FailWithError != null)
            {
                return Failed(taskId, FailWithError);
            }

            return polls <= RunningPolls ? Running(taskId, 0.45, "DiT diffusion") : Succeeded(taskId, FilesPerTask);
        }

        if (path.EndsWith("v1/audio", StringComparison.Ordinal))
        {
            Downloads.Add(request.RequestUri.Query);
            if (DownloadOverrides.Count > 0)
            {
                return DownloadOverrides.Dequeue()();
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.ASCII.GetBytes("ID3fake-mp3-bytes"))
            };
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public void ForgetAllTasks()
    {
        lock (_gate)
        {
            _polls.Clear();
        }
    }

    public static HttpResponseMessage Envelope(JsonNode data) =>
        Json(new JsonObject { ["data"] = data, ["code"] = 200, ["error"] = null, ["timestamp"] = 1, ["extra"] = null });

    public static HttpResponseMessage Json(JsonNode node) =>
        new(HttpStatusCode.OK) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage QueryAnswer(string taskId, int status, JsonArray result, string progressText = "") =>
        Envelope(new JsonArray(new JsonObject
        {
            ["task_id"] = taskId,
            ["status"] = status,
            ["result"] = result.ToJsonString(),
            ["progress_text"] = progressText
        }));

    public static HttpResponseMessage Running(string taskId, double progress, string stage) =>
        QueryAnswer(taskId, 0, new JsonArray(new JsonObject
        {
            ["file"] = "",
            ["status"] = 0,
            ["progress"] = progress,
            ["stage"] = stage,
            ["error"] = null
        }));

    public static HttpResponseMessage Succeeded(string taskId, int files) =>
        QueryAnswer(taskId, 1, new JsonArray(Enumerable.Range(1, files).Select(n => (JsonNode)new JsonObject
        {
            ["file"] = $"/v1/audio?path=%2Ftmp%2Fapi_audio%2F{taskId}-{n}.mp3",
            ["wave"] = "",
            ["status"] = 1,
            ["prompt"] = "rewritten caption",
            ["lyrics"] = "[Verse]\nla",
            ["metas"] = new JsonObject
            {
                ["bpm"] = 120,
                ["duration"] = 123.0,
                ["genres"] = "synthwave",
                ["keyscale"] = "C Major",
                ["timesignature"] = "4"
            }
        }).ToArray()));

    public static HttpResponseMessage Failed(string taskId, string error) =>
        QueryAnswer(taskId, 2, new JsonArray(new JsonObject { ["file"] = "", ["status"] = 2, ["error"] = error }));

    /// <summary>What the real server says about an id it does not know (query_result_service.py).</summary>
    public static HttpResponseMessage Lost(string taskId) =>
        Envelope(new JsonArray(new JsonObject { ["task_id"] = taskId, ["result"] = "[]", ["status"] = 0 }));
}

internal sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "automaton-music-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class JsonTestExtensions
{
    public static string Str(this JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : obj[name]?.ToJsonString() ?? "";
}
