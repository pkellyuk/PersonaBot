using System.Globalization;
using System.Text;
using Automaton.Core.Abstracts;
using Automaton.Core.Faces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

/// <summary>
/// Person detection and face identification for a chat, through the local face server - the
/// FaceDetect pipeline (YOLO26 finds people, InsightFace names faces against the registered
/// people). The chat can start and stop the server and the camera, ask who is there, and manage
/// the registered people; registering and removing a person asks the user first.
/// </summary>
public class FaceDetectTool : BaseTool<FaceDetectToolParameters>
{
    private static readonly string[] Actions =
        ["status", "start_server", "stop_server", "start_camera", "stop_camera", "look", "list_people", "register", "rename", "remove"];

    private readonly IConfigService _configService;
    private readonly FaceServerLauncher _launcher;

    public FaceDetectTool(IConfigService configService)
        : this(configService, new FaceServerLauncher())
    {
    }

    public FaceDetectTool(IConfigService configService, FaceServerLauncher launcher)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));

        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["action"] = Property("string",
                    "status: is the face server up, are its models loaded, is the camera on, how many people are registered. " +
                    "start_server / stop_server: the face server itself (models load in about ten seconds). " +
                    "start_camera / stop_camera: keep the webcam running for continuous detection. " +
                    "look: who is in front of the camera now - people seen, faces, and the name of each face it recognises " +
                    "(with the camera off it takes one frame and closes the camera again). " +
                    "list_people: the registered people. register: register the largest face in view under a name (asks the user). " +
                    "rename: rename a registered person. remove: forget a registered person (asks the user).",
                    Actions.ToList()),
                ["name"] = Property("string", "For register, rename and remove: the person's name."),
                ["new_name"] = Property("string", "For rename: what to call them now."),
                ["include_image"] = Property("boolean", "For look: also attach the camera frame, with the boxes and names drawn on, so you can see it. Default false.")
            },
            new List<string> { "action" });
    }

    public override string Id => FaceDetectToolInfo.ToolId;

    public override string Description =>
        "Sees who is in front of this PC's webcam: finds people (YOLO26) and recognises registered faces (InsightFace), through the local face server. " +
        "Use look to find out who is there; start the server first if status says it is not running.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(FaceDetectToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        var action = parameters.Action?.Trim().ToLowerInvariant() ?? string.Empty;
        AutomatonDebug.Log($"FaceDetectTool.ExecuteInternalAsync: Entry - {action}, name='{parameters.Name}', image={parameters.IncludeImage}");
        var config = _configService.LoadOrCreateConfig().FaceDetect ?? new FaceDetectConfig();
        if (!FaceDetectToolInfo.IsOffered(config))
        {
            AutomatonDebug.Log("FaceDetectTool.ExecuteInternalAsync: Exit - face detection is turned off");
            throw new InvalidOperationException("Face detection is turned off for chats. Tick \"Offer to chats\" on the Models page, Faces tab.");
        }

        using var client = new FaceDetectClient(config.ResolveServerUri());
        var token = context.CancellationToken;
        var result = action switch
        {
            "status" => await StatusAsync(client, config, token).ConfigureAwait(false),
            "start_server" => await StartServerAsync(client, config, token).ConfigureAwait(false),
            "stop_server" => StopServer(),
            "start_camera" => await StartCameraAsync(client, config, token).ConfigureAwait(false),
            "stop_camera" => await StopCameraAsync(client, token).ConfigureAwait(false),
            "look" => await LookAsync(client, parameters.IncludeImage == true, token).ConfigureAwait(false),
            "list_people" => await ListPeopleAsync(client, token).ConfigureAwait(false),
            "register" => await RegisterAsync(client, parameters, context).ConfigureAwait(false),
            "rename" => await RenameAsync(client, parameters, token).ConfigureAwait(false),
            "remove" => await RemoveAsync(client, parameters, context).ConfigureAwait(false),
            _ => throw new ArgumentException($"Unknown action '{parameters.Action}'. Use one of: {string.Join(", ", Actions)}.")
        };

        AutomatonDebug.Log($"FaceDetectTool.ExecuteInternalAsync: Exit - {action}: {result.Title}");
        return result;
    }

    private async Task<ToolResult> StatusAsync(FaceDetectClient client, FaceDetectConfig config, CancellationToken token)
    {
        var health = await client.GetHealthAsync(token).ConfigureAwait(false);
        if (health == null)
        {
            var plan = FaceServerLauncher.Plan(config, out var problem);
            return new ToolResult
            {
                Title = "Face server: not running",
                Output = plan == null
                    ? $"The face server is not running, and cannot be started yet: {problem}"
                    : $"The face server is not running. Use action start_server to start it ({config.ResolveServerUri()})."
            };
        }

        var status = await client.GetStatusAsync(token).ConfigureAwait(false);
        var text = new StringBuilder();
        text.AppendLine(status.Ready
            ? $"The face server is running with its models loaded (people: YOLO on {status.YoloDevice}; faces: InsightFace on {status.FaceDevice})."
            : status.Loading ? "The face server is running and still loading its models." : $"The face server is running but its models failed to load: {status.Error}");
        text.AppendLine(status.CameraRunning
            ? $"The camera ({status.CameraIndex}) is on, at {status.Fps:0.#} frames a second."
            : "The camera is off; look takes a single frame.");
        text.AppendLine($"{status.Registered} registered {(status.Registered == 1 ? "person" : "people")}; a face is named at a similarity of {status.Threshold:0.##} or more.");
        if (!string.IsNullOrWhiteSpace(status.Error) && status.Ready)
        {
            text.AppendLine($"Last camera problem: {status.Error}");
        }

        return new ToolResult { Title = status.CameraRunning ? "Face server: camera on" : "Face server: running", Output = text.ToString().TrimEnd() };
    }

    private async Task<ToolResult> StartServerAsync(FaceDetectClient client, FaceDetectConfig config, CancellationToken token)
    {
        var start = _launcher.Start(config, "chat", FaceServerLauncher.ShouldTieToThisProcess());
        if (start.Outcome == FaceServerStartOutcome.NotConfigured)
        {
            throw new InvalidOperationException(start.Message);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        FaceServerHealth? health;
        try
        {
            health = await _launcher.WaitUntilReadyAsync(config, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            health = await client.GetHealthAsync(token).ConfigureAwait(false);
        }

        if (health == null)
        {
            throw new InvalidOperationException($"The face server did not come up. Its log: {_launcher.LogFile}");
        }

        if (!string.IsNullOrWhiteSpace(health.Error))
        {
            throw new InvalidOperationException($"The face server started but its models failed to load: {health.Error}");
        }

        var already = start.Outcome == FaceServerStartOutcome.AlreadyRunning;
        return new ToolResult
        {
            Title = already ? "Face server already running" : "Face server started",
            Output = health.Ready
                ? $"{(already ? "The face server was already running" : "The face server is up")} with its models loaded. The camera is off until start_camera or look."
                : "The face server is up and still loading its models; try look in a few seconds."
        };
    }

    private ToolResult StopServer()
    {
        var stopped = _launcher.Stop();
        return new ToolResult
        {
            Title = stopped ? "Face server stopped" : "Face server not stopped",
            Output = stopped
                ? "Stopped the face server; its models are unloaded and the camera is off."
                : "No face server started by Automaton was running (one started by hand is left alone)."
        };
    }

    private static async Task<ToolResult> StartCameraAsync(FaceDetectClient client, FaceDetectConfig config, CancellationToken token)
    {
        await client.StartCameraAsync(config.CameraIndex, token).ConfigureAwait(false);
        return new ToolResult { Title = "Camera on", Output = $"The camera ({config.CameraIndex}) is on; detection runs continuously until stop_camera." };
    }

    private static async Task<ToolResult> StopCameraAsync(FaceDetectClient client, CancellationToken token)
    {
        await client.StopCameraAsync(token).ConfigureAwait(false);
        return new ToolResult { Title = "Camera off", Output = "The camera is off." };
    }

    private static async Task<ToolResult> LookAsync(FaceDetectClient client, bool includeImage, CancellationToken token)
    {
        var detections = await client.LookAsync(token).ConfigureAwait(false);
        var result = new ToolResult
        {
            Title = detections.Identified.Count > 0
                ? $"Sees {string.Join(", ", detections.Identified)}"
                : $"Sees {detections.PeopleSeen} {(detections.PeopleSeen == 1 ? "person" : "people")}",
            Output = DescribeDetections(detections),
            Metadata = new Dictionary<string, object>
            {
                ["peopleSeen"] = detections.PeopleSeen,
                ["facesSeen"] = detections.FacesSeen,
                ["identified"] = string.Join(", ", detections.Identified)
            }
        };

        if (!includeImage)
        {
            return result;
        }

        var frame = await client.GetFrameAsync(token).ConfigureAwait(false);
        if (frame == null)
        {
            result.Output += "\nNo camera frame was available to attach.";
            return result;
        }

        result.Attachments.Add(new ToolAttachment
        {
            Filename = $"face-look-{DateTime.Now:HHmmss}.jpg",
            Content = Convert.ToBase64String(frame),
            ContentType = "image/jpeg"
        });
        return result;
    }

    /// <summary>The detections as a short report the model can use directly.</summary>
    public static string DescribeDetections(FaceServerDetections detections)
    {
        if (detections == null)
        {
            throw new ArgumentNullException(nameof(detections));
        }

        var text = new StringBuilder();
        text.AppendLine(detections.PeopleSeen switch
        {
            0 => "No people are in view.",
            1 => "1 person is in view.",
            _ => $"{detections.PeopleSeen} people are in view."
        });

        if (detections.Faces.Count == 0)
        {
            text.AppendLine(detections.PeopleSeen > 0 ? "No faces are visible, so nobody could be identified." : "No faces are visible.");
        }

        foreach (var face in detections.Faces.OrderByDescending(face => face.Width))
        {
            var where = DescribePosition(face.Box, detections.FrameSize);
            text.AppendLine(face.Known
                ? $"- {face.Name}: recognised (similarity {face.Similarity.ToString("0.00", CultureInfo.InvariantCulture)}), face {face.Width}px wide, {where}."
                : $"- Unknown face (closest registered match {face.Similarity.ToString("0.00", CultureInfo.InvariantCulture)}), {face.Width}px wide, {where}.");
        }

        if (!string.IsNullOrWhiteSpace(detections.Time))
        {
            text.Append($"Frame taken {detections.Time}{(detections.CameraRunning ? " (camera running)" : " (single frame, camera closed again)")}.");
        }

        return text.ToString().TrimEnd();
    }

    private static string DescribePosition(int[] box, int[]? frameSize)
    {
        if (box == null || box.Length < 4 || frameSize == null || frameSize.Length < 2 || frameSize[0] <= 0)
        {
            return "position unknown";
        }

        var centre = (box[0] + box[2]) / 2.0 / frameSize[0];
        return centre < 0.33 ? "on the left of the picture" : centre > 0.67 ? "on the right of the picture" : "in the middle of the picture";
    }

    private static async Task<ToolResult> ListPeopleAsync(FaceDetectClient client, CancellationToken token)
    {
        var people = await client.GetPeopleAsync(token).ConfigureAwait(false);
        if (people.People.Count == 0)
        {
            return new ToolResult { Title = "No registered people", Output = $"Nobody is registered yet ({people.Database}). Use register with a name while they face the camera." };
        }

        var lines = people.People.Select((person, index) =>
            $"{index + 1}. {person.Name}{(string.IsNullOrWhiteSpace(person.Registered) ? string.Empty : $" (registered {person.Registered})")}");
        return new ToolResult
        {
            Title = $"{people.People.Count} registered {(people.People.Count == 1 ? "person" : "people")}",
            Output = string.Join("\n", lines)
        };
    }

    private static async Task<ToolResult> RegisterAsync(FaceDetectClient client, FaceDetectToolParameters parameters, ToolContext context)
    {
        var name = RequireName(parameters.Name, "register");
        if (context.AskPermissionCallback != null)
        {
            await context.AskPermissionCallback(new PermissionRequest
            {
                Permission = "face_register",
                Patterns = new List<string> { name },
                Metadata = new Dictionary<string, object> { ["name"] = name, ["action"] = "Register the face in view as this person" }
            }).ConfigureAwait(false);
        }

        var registration = await client.RegisterAsync(name, context.CancellationToken).ConfigureAwait(false);
        var warning = registration.FacesVisible > 1
            ? $" {registration.FacesVisible} faces were in view; the largest ({registration.FaceWidth}px wide) was used."
            : string.Empty;
        var small = registration.FaceWidth < 110
            ? " The face was small, so recognition may be unreliable; registering again closer to the camera would help."
            : string.Empty;
        return new ToolResult { Title = $"Registered {registration.Name}", Output = $"Registered {registration.Name} from a face {registration.FaceWidth}px wide.{warning}{small}" };
    }

    private static async Task<ToolResult> RenameAsync(FaceDetectClient client, FaceDetectToolParameters parameters, CancellationToken token)
    {
        var name = RequireName(parameters.Name, "rename");
        var newName = RequireName(parameters.NewName, "rename (new_name)");
        await client.RenameAsync(name, newName, token).ConfigureAwait(false);
        return new ToolResult { Title = $"Renamed {name} to {newName}", Output = $"{name} is now registered as {newName}." };
    }

    private static async Task<ToolResult> RemoveAsync(FaceDetectClient client, FaceDetectToolParameters parameters, ToolContext context)
    {
        var name = RequireName(parameters.Name, "remove");
        if (context.AskPermissionCallback != null)
        {
            await context.AskPermissionCallback(new PermissionRequest
            {
                Permission = "face_remove",
                Patterns = new List<string> { name },
                Metadata = new Dictionary<string, object> { ["name"] = name, ["action"] = "Forget this registered person" }
            }).ConfigureAwait(false);
        }

        await client.RemoveAsync(name, context.CancellationToken).ConfigureAwait(false);
        return new ToolResult { Title = $"Removed {name}", Output = $"{name} is no longer registered." };
    }

    private static string RequireName(string? name, string action)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException($"name is required for {action}.");
        }

        return name.Trim();
    }
}
