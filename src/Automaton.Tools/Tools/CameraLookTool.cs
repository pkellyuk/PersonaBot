using System.Text.Json.Serialization;
using Automaton.Core.Abstracts;
using Automaton.Core.Faces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Tools.Tools;

public class CameraLookToolParameters
{
    /// <summary>Optional: what the model wants to find out, echoed so the look stays on task.</summary>
    [JsonPropertyName("looking_for")]
    public string? LookingFor { get; set; }
}

/// <summary>
/// A picture of the room from this PC's webcam, attached for the chat's own vision to look at.
/// No detection models: the model sees the photograph and says what is there. Offered only when
/// "Offer camera snapshots to chats" is ticked on the Models page, Faces tab.
/// </summary>
public class CameraLookTool : BaseTool<CameraLookToolParameters>
{
    private readonly IConfigService _configService;
    private readonly CameraSnapshotService _snapshots;

    public CameraLookTool(IConfigService configService)
        : this(configService, new CameraSnapshotService())
    {
    }

    public CameraLookTool(IConfigService configService, CameraSnapshotService snapshots)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));

        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["looking_for"] = Property("string", "Optional: what you want to find out from the picture, e.g. \"is anyone at the desk\" or \"what is on the table\".")
            },
            new List<string>());
    }

    public override string Id => FaceDetectToolInfo.CameraToolId;

    public override string Description =>
        "Takes a photo of the room with this PC's webcam and shows it to you, so you can see what is there with your own vision. " +
        "Use it whenever seeing the room would help. (To recognise registered people by face, use face_detect instead.)";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(CameraLookToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        AutomatonDebug.Log($"CameraLookTool.ExecuteInternalAsync: Entry - looking for '{parameters.LookingFor}'");
        var config = _configService.LoadOrCreateConfig().FaceDetect ?? new FaceDetectConfig();
        if (!FaceDetectToolInfo.IsCameraOffered(config))
        {
            AutomatonDebug.Log("CameraLookTool.ExecuteInternalAsync: Exit - camera snapshots are turned off");
            throw new InvalidOperationException("Camera snapshots are turned off for chats. Tick \"Offer camera snapshots to chats\" on the Models page, Faces tab.");
        }

        var snapshot = await _snapshots.TakeAsync(config, context.CancellationToken).ConfigureAwait(false);
        var purpose = string.IsNullOrWhiteSpace(parameters.LookingFor)
            ? string.Empty
            : $" You wanted to find out: {parameters.LookingFor.Trim()}.";
        AutomatonDebug.Log($"CameraLookTool.ExecuteInternalAsync: Exit - {snapshot.Jpeg.Length / 1024}KB ({snapshot.Source})");
        return new ToolResult
        {
            Title = $"Camera snapshot {snapshot.TakenAt:HH:mm:ss}",
            Output = $"A photo of the room from the webcam, taken {snapshot.TakenAt:HH:mm:ss} ({snapshot.Source}), is attached.{purpose} " +
                     "Look at it and describe what you actually see; if no image reached you, say so rather than guessing.",
            Metadata = new Dictionary<string, object> { ["source"] = snapshot.Source, ["bytes"] = snapshot.Jpeg.Length },
            Attachments =
            {
                new ToolAttachment
                {
                    Filename = $"camera-{snapshot.TakenAt:HHmmss}.jpg",
                    Content = Convert.ToBase64String(snapshot.Jpeg),
                    ContentType = "image/jpeg"
                }
            }
        };
    }
}
