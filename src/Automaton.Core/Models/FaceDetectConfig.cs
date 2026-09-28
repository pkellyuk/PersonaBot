using System.Text.Json.Serialization;
using Automaton.Core.Services;

namespace Automaton.Core.Models;

/// <summary>
/// Settings for person detection and face identification through the local face server - the
/// FaceDetect pipeline (YOLO26 + InsightFace) served over HTTP. Lives in AppConfig, so the
/// headless chat hosts read the same live values as the desktop.
/// </summary>
public class FaceDetectConfig
{
    public const string DefaultServerUrl = "http://127.0.0.1:8095";

    /// <summary>Offer the face_detect tool to chats.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("serverUrl")]
    public string ServerUrl { get; set; } = DefaultServerUrl;

    /// <summary>
    /// The FaceDetect folder: holds yolo26s.pt and, unless <see cref="DatabasePath"/> says
    /// otherwise, known_people.json. Empty means %USERPROFILE%\dev\FaceDetect when that exists.
    /// </summary>
    [JsonPropertyName("folder")]
    public string Folder { get; set; } = string.Empty;

    /// <summary>known_people.json; empty means the one in <see cref="Folder"/>, shared with FaceDetect itself.</summary>
    [JsonPropertyName("databasePath")]
    public string DatabasePath { get; set; } = string.Empty;

    /// <summary>
    /// The python.exe with ultralytics, insightface, onnxruntime-gpu, opencv, fastapi and uvicorn.
    /// Empty looks for the newest pyenv-win Python, then python.exe on the PATH.
    /// </summary>
    [JsonPropertyName("pythonPath")]
    public string PythonPath { get; set; } = string.Empty;

    [JsonPropertyName("cameraIndex")]
    public int CameraIndex { get; set; }

    /// <summary>Where YOLO runs: "cuda:1" is the RTX 3060, as FaceDetect uses; "cpu" to keep it off the cards.</summary>
    [JsonPropertyName("yoloDevice")]
    public string YoloDevice { get; set; } = "cuda:1";

    /// <summary>InsightFace's GPU index (ctx_id); -1 runs it on the CPU.</summary>
    [JsonPropertyName("faceGpu")]
    public int FaceGpu { get; set; } = 1;

    /// <summary>Cosine similarity a face must reach to be named - FaceDetect's FACE_MATCH_THRESHOLD.</summary>
    [JsonPropertyName("matchThreshold")]
    public double MatchThreshold { get; set; } = 0.35;

    /// <summary>
    /// Offer the camera_look tool to chats: a plain picture of the room for the chat's own
    /// vision to look at. Separate from <see cref="Enabled"/> because it lets the model see
    /// the room whenever it chooses, and needs no face models at all.
    /// </summary>
    [JsonPropertyName("cameraLookEnabled")]
    public bool CameraLookEnabled { get; set; }

    /// <summary>The desktop starts the server when Automaton opens.</summary>
    [JsonPropertyName("autoStart")]
    public bool AutoStart { get; set; }

    /// <summary>The folder, or the usual one when none is set and it exists.</summary>
    public string? ResolveFolder()
    {
        if (!string.IsNullOrWhiteSpace(Folder))
        {
            return Folder.Trim();
        }

        var usual = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "dev", "FaceDetect");
        return Directory.Exists(usual) ? usual : null;
    }

    /// <summary>known_people.json: the setting, or the one in the folder.</summary>
    public string? ResolveDatabasePath()
    {
        if (!string.IsNullOrWhiteSpace(DatabasePath))
        {
            return DatabasePath.Trim();
        }

        var folder = ResolveFolder();
        return folder == null ? null : Path.Combine(folder, "known_people.json");
    }

    /// <summary>The python.exe to run the server with, or null when none is found.</summary>
    public string? ResolvePython()
    {
        if (!string.IsNullOrWhiteSpace(PythonPath))
        {
            return PythonPath.Trim();
        }

        // pyenv-win is how this PC's Python with the FaceDetect packages was installed; the shim
        // on the PATH is a .bat, which cmd would run but whose process is not the server.
        var pyenvVersions = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pyenv", "pyenv-win", "versions");
        if (Directory.Exists(pyenvVersions))
        {
            var newest = Directory.GetDirectories(pyenvVersions)
                .Select(folder => (Folder: folder, Version: Version.TryParse(Path.GetFileName(folder), out var version) ? version : null))
                .Where(entry => entry.Version != null && File.Exists(Path.Combine(entry.Folder, "python.exe")))
                .OrderByDescending(entry => entry.Version)
                .Select(entry => Path.Combine(entry.Folder, "python.exe"))
                .FirstOrDefault();
            if (newest != null)
            {
                return newest;
            }
        }

        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                continue;
            }

            try
            {
                var candidate = Path.Combine(folder.Trim(), "python.exe");
                if (File.Exists(candidate) && !candidate.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
                // A malformed PATH entry is skipped, not fatal.
            }
        }

        return null;
    }

    /// <summary>The server's base address; a malformed setting falls back to the default.</summary>
    public Uri ResolveServerUri()
    {
        var text = string.IsNullOrWhiteSpace(ServerUrl) ? DefaultServerUrl : ServerUrl.Trim();
        if (!text.EndsWith('/'))
        {
            text += "/";
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return uri;
        }

        AutomatonDebug.LogWarning($"FaceDetectConfig.ResolveServerUri: '{ServerUrl}' is not an http(s) address; using {DefaultServerUrl}");
        return new Uri(DefaultServerUrl + "/");
    }
}
