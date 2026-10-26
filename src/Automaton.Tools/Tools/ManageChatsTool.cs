using System.Text;
using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

/// <summary>
/// Lists, renames, archives and restores chats, on this device or any connected one.
///
/// It only ever changes the device it runs on, through <see cref="ChatThreadCommands"/>.
/// Reaching another device is the generic tool_invoke RPC: given a deviceId, BaseTool runs
/// this same tool over there, where the chat's row and the UI showing it both live. That
/// matters because each app holds its tree in memory and saves it back over the table, so
/// a change has to be made where it can be told about it.
///
/// Archiving hides a chat everywhere - the sidebar, the phone, the WebUI and peers' trees -
/// and keeps all of it, so restore puts it back as it was.
/// </summary>
public class ManageChatsTool : BaseTool<ManageChatsToolParameters>, IRemoteInvokable
{
    /// <summary>The tool's id, for callers that invoke it on another device.</summary>
    public const string ToolId = "manage_chats";

    /// <summary>Metadata key under which 'list' returns its chats as <see cref="ChatThreadSummary"/> records.</summary>
    public const string ChatsMetadataKey = "chats";

    private static readonly TimeSpan AllDevicesListTimeout = TimeSpan.FromSeconds(20);

    private readonly Func<ChatThreadCommands> _commandsFactory;

    public ManageChatsTool()
        : this(() => ChatThreadCommands.Default)
    {
    }

    /// <summary>Takes the commands from <paramref name="commandsFactory"/>, so tests can give it their own database.</summary>
    public ManageChatsTool(Func<ChatThreadCommands> commandsFactory)
    {
        AutomatonDebug.Log("ManageChatsTool: Constructor entry");

        _commandsFactory = commandsFactory ?? throw new ArgumentNullException(nameof(commandsFactory));

        AutomatonDebug.Log("ManageChatsTool: Constructor exit");
    }

    public override string Id => ToolId;

    public override string Description =>
        "List, rename, archive or restore chats - on this device or on any connected Automaton device. " +
        "'list' shows the chats with their ids (includeArchived or archivedOnly for archived ones, allDevices for every device at once). " +
        "'rename' gives a chat a new name. 'archive' hides a chat from every chat list and tree without losing anything in it. " +
        "'restore' brings an archived chat back exactly as it was. " +
        "Name the chat by id or exact name; leave chat out to act on the chat you are in. " +
        "For a chat on another device, set deviceId to that device's name or id - 'list' with allDevices shows which device each chat is on.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["action"] = Property("string", "What to do.", new List<string> { "list", "rename", "archive", "restore" }),
            ["chat"] = Property("string",
                "The chat to rename, archive or restore: its id from 'list', or its exact name. Leave out to act on the chat you are in. " +
                "If several chats share the name you are told their ids."),
            ["name"] = Property("string", "The new name. Required for 'rename'."),
            ["project"] = Property("string", "Optional. Only chats in this project (id or name) - narrows 'list', and a name lookup."),
            ["includeArchived"] = Property("boolean", "For 'list': show archived chats as well, marked as archived."),
            ["archivedOnly"] = Property("boolean", "For 'list': show only the archived chats - the ones 'restore' can bring back."),
            ["allDevices"] = Property("boolean", "For 'list': this device's chats and those of every connected device, each under its device."),
            ["deviceId"] = Property("string",
                "Optional. The Automaton device the chat is on, by device name or id. Leave unset for this device.")
        },
        new List<string> { "action" });

    protected override async Task<ToolResult> ExecuteInternalAsync(ManageChatsToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log($"ManageChatsTool.ExecuteInternalAsync: Entry - action={parameters?.Action}, chat={parameters?.Chat}, project={parameters?.Project}, allDevices={parameters?.AllDevices}");

        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        var action = parameters.Action?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(action))
        {
            throw new ArgumentException("An action is required: list, rename, archive or restore.");
        }

        // A headless chat host shares its parent app's database, so the chats here are
        // the parent's, and only the parent can tell its own UI about a change. Hand the
        // call over to it, naming the chat this turn is in when none was given.
        if (DeviceIdentityService.HasIdentityOverride)
        {
            return await ForwardFromHeadlessHostAsync(parameters, context).ConfigureAwait(false);
        }

        var result = action switch
        {
            "list" => parameters.AllDevices == true
                ? await ListAllDevicesAsync(parameters, context).ConfigureAwait(false)
                : List(parameters),
            "rename" => Rename(parameters, context),
            "archive" => SetArchived(parameters, context, archived: true),
            "restore" => SetArchived(parameters, context, archived: false),
            _ => throw new ArgumentException($"Unknown action '{parameters.Action}'. Use list, rename, archive or restore.")
        };

        AutomatonDebug.Log($"ManageChatsTool.ExecuteInternalAsync: Exit - action={action}, title={result.Title}");
        return result;
    }

    private ToolResult List(ManageChatsToolParameters parameters)
    {
        AutomatonDebug.Log("ManageChatsTool.List: Entry");

        var archivedOnly = parameters.ArchivedOnly == true;
        var includeArchived = archivedOnly || parameters.IncludeArchived == true;
        var chats = _commandsFactory().List(includeArchived, archivedOnly, parameters.Project);

        var output = new StringBuilder();
        AppendChats(output, chats, archivedOnly);

        AutomatonDebug.Log($"ManageChatsTool.List: Exit - {chats.Count} chat(s)");
        return new ToolResult
        {
            Title = archivedOnly ? $"{chats.Count} archived chat(s)" : $"{chats.Count} chat(s)",
            Output = output.ToString().TrimEnd(),
            Metadata = new Dictionary<string, object>
            {
                ["count"] = chats.Count,
                ["archivedCount"] = chats.Count(chat => chat.IsArchived),
                // For a UI asking a peer for its list (the desktop's Archived chats view):
                // the same chats as data, so nothing has to read them back out of the text.
                [ChatsMetadataKey] = chats
            }
        };
    }

    private static void AppendChats(StringBuilder output, IReadOnlyList<ChatThreadSummary> chats, bool archivedOnly)
    {
        if (chats.Count == 0)
        {
            output.AppendLine(archivedOnly ? "No archived chats." : "No chats.");
            return;
        }

        foreach (var project in chats.GroupBy(chat => (chat.ProjectId, chat.ProjectName)))
        {
            output.AppendLine($"Project: {project.Key.ProjectName} [{project.Key.ProjectId}]");
            foreach (var chat in project)
            {
                var archived = chat.IsArchived
                    ? $" (archived{(string.IsNullOrWhiteSpace(chat.ArchivedAt) ? string.Empty : $" {chat.ArchivedAt}")})"
                    : string.Empty;
                output.AppendLine($"  - {chat.Name} [{chat.ThreadId}]{archived}");
            }
        }
    }

    private async Task<ToolResult> ListAllDevicesAsync(ManageChatsToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log("ManageChatsTool.ListAllDevicesAsync: Entry");

        var rpc = RemoteSessionService.Current;
        var archivedOnly = parameters.ArchivedOnly == true;
        var includeArchived = archivedOnly || parameters.IncludeArchived == true;

        var output = new StringBuilder();
        var localIdentity = new DeviceIdentityService().LoadOrCreate();
        output.AppendLine($"# This device: {localIdentity.DeviceName} (deviceId: {localIdentity.DeviceId})");
        AppendChats(output, _commandsFactory().List(includeArchived, archivedOnly, parameters.Project), archivedOnly);

        if (rpc == null)
        {
            output.AppendLine();
            output.AppendLine("No other devices: this device is not connected to any.");
            AutomatonDebug.Log("ManageChatsTool.ListAllDevicesAsync: Exit - no connection service");
            return new ToolResult { Title = "Chats on this device", Output = output.ToString().TrimEnd() };
        }

        // Headless hosts share their parent's database, so asking one would list the
        // parent's chats a second time under the host's name.
        var devices = rpc.GetOtherDevices()
            .Where(device => !DeviceIdentityService.IsHeadlessHostId(device.DeviceId))
            .ToList();

        var forwardedArgs = JsonSerializer.Serialize(new ManageChatsToolParameters
        {
            Action = "list",
            Project = parameters.Project,
            IncludeArchived = parameters.IncludeArchived,
            ArchivedOnly = parameters.ArchivedOnly
        });

        var replies = await Task.WhenAll(devices.Select(async device =>
        {
            if (!string.Equals(device.Status, "online", StringComparison.OrdinalIgnoreCase))
            {
                return (device, Text: $"Not asked: the device is {device.Status}.");
            }

            try
            {
                var response = await rpc
                    .InvokeRemoteToolAsync(device.DeviceId, Id, forwardedArgs, AllDevicesListTimeout, context.CancellationToken)
                    .ConfigureAwait(false);

                if (!string.IsNullOrEmpty(response.Error))
                {
                    return (device, Text: $"Could not list: {response.Error}");
                }

                var remote = string.IsNullOrEmpty(response.ResultJson)
                    ? null
                    : JsonSerializer.Deserialize<ToolResult>(response.ResultJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                return (device, Text: remote?.Output ?? "Returned nothing.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !context.CancellationToken.IsCancellationRequested)
            {
                AutomatonDebug.LogWarning($"ManageChatsTool.ListAllDevicesAsync: {device.DeviceName} [{device.DeviceId}] failed - {ex.Message}");
                return (device, Text: $"Could not list: {ex.Message}");
            }
        })).ConfigureAwait(false);

        foreach (var (device, text) in replies)
        {
            output.AppendLine();
            output.AppendLine($"# {device.DeviceName} (deviceId: {device.DeviceId})");
            output.AppendLine(text);
        }

        AutomatonDebug.Log($"ManageChatsTool.ListAllDevicesAsync: Exit - asked {devices.Count} other device(s)");
        return new ToolResult
        {
            Title = $"Chats on {devices.Count + 1} device(s)",
            Output = output.ToString().TrimEnd(),
            Metadata = new Dictionary<string, object>
            {
                ["deviceCount"] = devices.Count + 1
            }
        };
    }

    private ToolResult Rename(ManageChatsToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log($"ManageChatsTool.Rename: Entry - chat={parameters.Chat}, name={parameters.Name}");

        if (string.IsNullOrWhiteSpace(parameters.Name))
        {
            throw new ArgumentException("'rename' needs the new name in 'name'.");
        }

        var commands = _commandsFactory();
        var thread = commands.Resolve(ResolveChatArgument(parameters, context), parameters.Project);
        var outcome = commands.Rename(thread, parameters.Name);

        AutomatonDebug.Log($"ManageChatsTool.Rename: Exit - changed={outcome.Changed}");
        return ToResult(outcome.Changed ? "Renamed chat" : "Chat not renamed", outcome);
    }

    private ToolResult SetArchived(ManageChatsToolParameters parameters, ToolContext context, bool archived)
    {
        AutomatonDebug.Log($"ManageChatsTool.SetArchived: Entry - chat={parameters.Chat}, archived={archived}");

        var commands = _commandsFactory();
        var thread = commands.Resolve(ResolveChatArgument(parameters, context), parameters.Project);
        var outcome = commands.SetArchived(thread, archived);

        AutomatonDebug.Log($"ManageChatsTool.SetArchived: Exit - changed={outcome.Changed}");
        var title = archived
            ? outcome.Changed ? "Archived chat" : "Chat already archived"
            : outcome.Changed ? "Restored chat" : "Chat was not archived";
        return ToResult(title, outcome);
    }

    /// <summary>
    /// The chat named in the call, else the chat this turn belongs to. A call that came
    /// from another device has no chat of its own here, so it must name one.
    /// </summary>
    private static string ResolveChatArgument(ManageChatsToolParameters parameters, ToolContext context)
    {
        if (!string.IsNullOrWhiteSpace(parameters.Chat))
        {
            return parameters.Chat.Trim();
        }

        if (!string.IsNullOrWhiteSpace(context.ConversationStateId))
        {
            AutomatonDebug.Log($"ManageChatsTool.ResolveChatArgument: no chat given, using this chat {context.ConversationStateId}");
            return context.ConversationStateId;
        }

        throw new ArgumentException("Name the chat in 'chat' (its id or exact name). Use 'list' to see them.");
    }

    private static ToolResult ToResult(string title, ChatThreadCommandResult outcome)
    {
        var metadata = new Dictionary<string, object>
        {
            ["changed"] = outcome.Changed
        };

        if (outcome.Thread != null)
        {
            metadata["chatId"] = outcome.Thread.ThreadId;
            metadata["name"] = outcome.Thread.Name;
            metadata["projectId"] = outcome.Thread.ProjectId;
            metadata["archived"] = outcome.Thread.IsArchived;
        }

        return new ToolResult
        {
            Title = title,
            Output = outcome.Message,
            Metadata = metadata
        };
    }

    private async Task<ToolResult> ForwardFromHeadlessHostAsync(ManageChatsToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log("ManageChatsTool.ForwardFromHeadlessHostAsync: Entry");

        var rpc = RemoteSessionService.Current
            ?? throw new InvalidOperationException("This headless host has no connection to the app that owns its chats.");

        var ownerDeviceId = DeviceIdentityService.TryReadStoredDeviceId();
        if (string.IsNullOrWhiteSpace(ownerDeviceId))
        {
            throw new InvalidOperationException("This headless host could not work out which app owns its chats.");
        }

        var forwarded = new ManageChatsToolParameters
        {
            Action = parameters.Action,
            Chat = string.IsNullOrWhiteSpace(parameters.Chat) && !IsListAction(parameters.Action)
                ? context.ConversationStateId
                : parameters.Chat,
            Name = parameters.Name,
            Project = parameters.Project,
            IncludeArchived = parameters.IncludeArchived,
            ArchivedOnly = parameters.ArchivedOnly,
            AllDevices = parameters.AllDevices
        };

        var response = await rpc
            .InvokeRemoteToolAsync(ownerDeviceId, Id, JsonSerializer.Serialize(forwarded), cancellationToken: context.CancellationToken)
            .ConfigureAwait(false);

        if (!string.IsNullOrEmpty(response.Error))
        {
            throw new InvalidOperationException(response.Error);
        }

        var result = string.IsNullOrEmpty(response.ResultJson)
            ? null
            : JsonSerializer.Deserialize<ToolResult>(response.ResultJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        AutomatonDebug.Log($"ManageChatsTool.ForwardFromHeadlessHostAsync: Exit - owner={ownerDeviceId}, gotResult={result != null}");
        return result ?? throw new InvalidOperationException("The app that owns this host's chats returned no result.");
    }

    private static bool IsListAction(string? action) =>
        string.Equals(action?.Trim(), "list", StringComparison.OrdinalIgnoreCase);
}
