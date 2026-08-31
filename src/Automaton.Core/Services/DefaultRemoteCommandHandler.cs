using System.Text;
using Automaton.Core.Models;
using Automaton.Core.Interfaces;
using System.Text.Json;

namespace Automaton.Core.Services;

public sealed class DefaultRemoteCommandHandler : IRemoteCommandHandler
{
    private sealed class RemoteProjectDescriptor
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public int ThreadCount { get; init; }
    }

    private sealed class RemoteThreadDescriptor
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string ProjectId { get; init; } = string.Empty;
        public string ProjectName { get; init; } = string.Empty;
        public string ProjectPath { get; init; } = string.Empty;
        public bool AutomationEnabled { get; init; }
        public string LastModifiedAt { get; init; } = string.Empty;
    }

    private const int MaxFileBytes = 16 * 1024;
    private const int MaxListEntries = 200;

    private readonly DeviceIdentityService _deviceIdentityService;
    private readonly DeviceTopologyService _deviceTopologyService;
    private readonly IAutomatonControlService? _automatonControlService;
    private readonly IRemoteConversationService? _remoteConversationService;
    private readonly string _workingDirectory;

    public DefaultRemoteCommandHandler(
        DeviceIdentityService deviceIdentityService,
        DeviceTopologyService deviceTopologyService,
        IAutomatonControlService? automatonControlService,
        IRemoteConversationService? remoteConversationService,
        string workingDirectory)
    {
        AutomatonDebug.Log("DefaultRemoteCommandHandler: Constructor entry");
        _deviceIdentityService = deviceIdentityService;
        _deviceTopologyService = deviceTopologyService;
        _automatonControlService = automatonControlService;
        _remoteConversationService = remoteConversationService;
        _workingDirectory = Path.GetFullPath(workingDirectory);
        AutomatonDebug.Log($"DefaultRemoteCommandHandler: Constructor exit - workingDirectory={_workingDirectory}");
    }

    public string GetWelcomeText()
    {
        AutomatonDebug.Log("DefaultRemoteCommandHandler.GetWelcomeText: Entry");
        var identity = _deviceIdentityService.LoadOrCreate();
        var result = $"{identity.DeviceName} is ready.\nCommands: help, device, devices, projects [--json], threads [project] [--json], thread <thread>, thread new <project> [--json], thread automation <thread> <on|off>, goals [project], conversation <thread|workspace>, conversation-send <thread> --base64 <message> [--json], conversation-clear <thread>, automation [start|stop], pwd, ls [path], cat <path>";
        AutomatonDebug.Log("DefaultRemoteCommandHandler.GetWelcomeText: Exiting");
        return result;
    }

    public async Task<RemoteCommandResult> ExecuteAsync(string commandText, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"DefaultRemoteCommandHandler.ExecuteAsync: Entry - commandText={commandText?.Substring(0, Math.Min(50, commandText?.Length ?? 0))}...");
        var trimmed = (commandText ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            AutomatonDebug.Log("DefaultRemoteCommandHandler.ExecuteAsync: No command received");
            return new RemoteCommandResult
            {
                Success = false,
                Output = "No command received. Try `help`."
            };
        }

        var parts = SplitCommand(trimmed);
        var command = parts[0].ToLowerInvariant();
        var argument = parts.Count > 1 ? string.Join(' ', parts.Skip(1)) : string.Empty;

        var result = command switch
        {
            "help" => Success("Commands:\n- help\n- device\n- devices\n- projects [--json]\n- threads [project] [--json]\n- thread <thread>\n- thread new <project> [--json]\n- thread automation <thread> <on|off>\n- goals [project]\n- conversation <thread|workspace>\n- conversation-send <thread> --base64 <message> [--json]\n- conversation-clear <thread>\n- automation [start|stop]\n- pwd\n- ls [path]\n- cat <path>"),
            "device" => DescribeDevice(),
            "devices" => DescribeDevices(),
            "projects" => DescribeProjects(argument),
            "threads" => DescribeThreads(argument),
            "thread" => DescribeThread(argument),
            "goals" => DescribeGoals(argument),
            "conversation" => DescribeConversation(argument),
            "conversation-send" => await SendConversationMessageAsync(argument, cancellationToken),
            "conversation-clear" => ClearConversation(argument),
            "automation" => await DescribeAutomationAsync(argument, cancellationToken),
            "pwd" => Success(_workingDirectory),
            "ls" => await ListDirectoryAsync(argument, cancellationToken),
            "cat" => await ReadFileAsync(argument, cancellationToken),
            _ => Failure($"Unknown command: {command}. Try `help`.")
        };
        AutomatonDebug.Log($"DefaultRemoteCommandHandler.ExecuteAsync: Exiting - command={command}, success={result.Success}");
        return result;
    }

    private RemoteCommandResult DescribeDevice()
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        var lines = new[]
        {
            $"name: {identity.DeviceName}",
            $"id: {identity.DeviceId}",
            $"platform: {identity.Platform.ToString().ToLowerInvariant()}",
            $"workingDirectory: {_workingDirectory}"
        };

        return Success(string.Join(Environment.NewLine, lines));
    }

    private RemoteCommandResult DescribeDevices()
    {
        var devices = _deviceTopologyService.Devices;
        if (devices.Count == 0)
        {
            return Success("No topology is available yet.");
        }

        var builder = new StringBuilder();
        foreach (var device in devices.OrderBy(d => d.Role).ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase))
        {
            builder.AppendLine($"{device.DeviceName} [{device.Role}/{device.Platform}] {device.Status} :: {device.DeviceId}");
        }

        return Success(builder.ToString().TrimEnd());
    }

    private RemoteCommandResult DescribeProjects(string argument)
    {
        var normalizedArgument = (argument ?? string.Empty).Trim();
        var jsonOutput = false;
        if (!string.IsNullOrWhiteSpace(normalizedArgument))
        {
            var parts = SplitCommand(normalizedArgument);
            if (parts.Remove("--json"))
            {
                jsonOutput = true;
                normalizedArgument = string.Join(' ', parts).Trim();
            }
        }

        var db = ConfigDatabase.Instance;
        var projects = db.Query(@"
            SELECT p.Id, p.Name, p.Path, COUNT(t.Id) AS ThreadCount
            FROM Projects p
            LEFT JOIN Threads t ON t.ProjectId = p.Id
            GROUP BY p.Id, p.Name, p.Path
            ORDER BY p.UpdatedAt DESC");

        if (projects.Count == 0)
        {
            return jsonOutput ? Success("[]") : Success("No projects are configured on this device.");
        }

        var descriptors = projects
            .Take(MaxListEntries)
            .Select(project => new RemoteProjectDescriptor
            {
                Id = project["Id"] as string ?? string.Empty,
                Name = project["Name"] as string ?? "(unnamed)",
                Path = project["Path"] as string ?? string.Empty,
                ThreadCount = Convert.ToInt32(project["ThreadCount"] ?? 0)
            })
            .ToList();

        if (jsonOutput)
        {
            return Success(JsonSerializer.Serialize(descriptors));
        }

        var builder = new StringBuilder();
        foreach (var project in descriptors)
        {
            builder.AppendLine($"{project.Name} [{project.Id}]");
            builder.AppendLine($"  path: {project.Path}");
            builder.AppendLine($"  threads: {project.ThreadCount}");
        }

        return Success(builder.ToString().TrimEnd());
    }

    private RemoteCommandResult DescribeThreads(string argument)
    {
        var db = ConfigDatabase.Instance;
        var normalizedArgument = (argument ?? string.Empty).Trim();
        var jsonOutput = false;
        if (!string.IsNullOrWhiteSpace(normalizedArgument))
        {
            var parts = SplitCommand(normalizedArgument);
            if (parts.Remove("--json"))
            {
                jsonOutput = true;
                normalizedArgument = string.Join(' ', parts).Trim();
            }
        }

        var project = ResolveProject(normalizedArgument);
        if (!string.IsNullOrWhiteSpace(normalizedArgument) && project == null)
        {
            return Failure($"Project not found: {normalizedArgument}");
        }

        List<Dictionary<string, object?>> rows;
        if (project != null)
        {
            rows = db.Query(@"
                SELECT t.Id, t.Name, t.IsAutomationEnabled, t.LastModifiedAt, p.Id AS ProjectId, p.Name AS ProjectName, p.Path AS ProjectPath
                FROM Threads t
                INNER JOIN Projects p ON p.Id = t.ProjectId
                WHERE p.Id = @ProjectId
                ORDER BY t.LastModifiedAt DESC",
                new Microsoft.Data.Sqlite.SqliteParameter("@ProjectId", project.Value.Id));
        }
        else
        {
            rows = db.Query(@"
                SELECT t.Id, t.Name, t.IsAutomationEnabled, t.LastModifiedAt, p.Id AS ProjectId, p.Name AS ProjectName, p.Path AS ProjectPath
                FROM Threads t
                INNER JOIN Projects p ON p.Id = t.ProjectId
                ORDER BY t.LastModifiedAt DESC");
        }

        if (rows.Count == 0)
        {
            var emptyMessage = project == null
                ? "No threads are configured on this device."
                : $"No threads found for project '{project.Value.Name}'.";

            return jsonOutput ? Success("[]") : Success(emptyMessage);
        }

        var descriptors = rows
            .Take(MaxListEntries)
            .Select(row => new RemoteThreadDescriptor
            {
                Id = row["Id"] as string ?? string.Empty,
                Name = row["Name"] as string ?? "(thread)",
                ProjectId = row["ProjectId"] as string ?? string.Empty,
                ProjectName = row["ProjectName"] as string ?? "(project)",
                ProjectPath = row["ProjectPath"] as string ?? string.Empty,
                AutomationEnabled = Convert.ToInt32(row["IsAutomationEnabled"] ?? 0) == 1,
                LastModifiedAt = row["LastModifiedAt"] as string ?? string.Empty
            })
            .ToList();

        if (jsonOutput)
        {
            return Success(JsonSerializer.Serialize(descriptors));
        }

        var builder = new StringBuilder();
        foreach (var thread in descriptors)
        {
            var automationEnabled = thread.AutomationEnabled ? "automation:on" : "automation:off";
            builder.AppendLine($"{thread.ProjectName} :: {thread.Name} [{thread.Id}] {automationEnabled} {thread.LastModifiedAt}");
        }

        if (rows.Count > MaxListEntries)
        {
            builder.AppendLine($"... truncated to {MaxListEntries} threads");
        }

        return Success(builder.ToString().TrimEnd());
    }

    private RemoteCommandResult DescribeGoals(string argument)
    {
        var db = ConfigDatabase.Instance;
        var project = ResolveProject(argument);
        if (!string.IsNullOrWhiteSpace(argument) && project == null)
        {
            return Failure($"Project not found: {argument}");
        }

        List<Dictionary<string, object?>> rows;
        if (project != null)
        {
            rows = db.Query(@"
                SELECT g.Id, g.Description, g.Status, g.WorkingFolder, p.Name AS ProjectName
                FROM Goals g
                INNER JOIN Projects p ON p.Id = g.ProjectId
                WHERE p.Id = @ProjectId
                ORDER BY g.UpdatedAt DESC",
                new Microsoft.Data.Sqlite.SqliteParameter("@ProjectId", project.Value.Id));
        }
        else
        {
            rows = db.Query(@"
                SELECT g.Id, g.Description, g.Status, g.WorkingFolder, p.Name AS ProjectName
                FROM Goals g
                INNER JOIN Projects p ON p.Id = g.ProjectId
                ORDER BY g.UpdatedAt DESC");
        }

        if (rows.Count == 0)
        {
            return Success(project == null
                ? "No goals are stored on this device."
                : $"No goals found for project '{project.Value.Name}'.");
        }

        var builder = new StringBuilder();
        foreach (var row in rows.Take(MaxListEntries))
        {
            var projectName = row["ProjectName"] as string ?? "(project)";
            var description = row["Description"] as string ?? "(goal)";
            var id = row["Id"] as string ?? string.Empty;
            var status = Convert.ToString(row["Status"]) ?? "unknown";
            var workingFolder = row["WorkingFolder"] as string ?? string.Empty;
            builder.AppendLine($"{projectName} :: {description} [{id}] status:{status}");
            if (!string.IsNullOrWhiteSpace(workingFolder))
            {
                builder.AppendLine($"  workingFolder: {workingFolder}");
            }
        }

        if (rows.Count > MaxListEntries)
        {
            builder.AppendLine($"... truncated to {MaxListEntries} goals");
        }

        return Success(builder.ToString().TrimEnd());
    }

    private RemoteCommandResult DescribeThread(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            return Failure("Usage: thread <thread> OR thread new <project> [--json] OR thread automation <thread> <on|off>");
        }

        var normalized = argument.Trim();
        if (normalized.StartsWith("new ", StringComparison.OrdinalIgnoreCase))
        {
            return CreateThread(normalized["new ".Length..]);
        }

        if (normalized.StartsWith("automation ", StringComparison.OrdinalIgnoreCase))
        {
            return SetThreadAutomation(normalized["automation ".Length..]);
        }

        var thread = ResolveThread(normalized);
        if (thread == null)
        {
            return Failure($"Thread not found: {normalized}");
        }

        var row = ConfigDatabase.Instance.Query(@"
            SELECT t.Id,
                   t.Name,
                   t.StateFilePath,
                   t.IsAutomationEnabled,
                   t.CreatedAt,
                   t.LastModifiedAt,
                   p.Id AS ProjectId,
                   p.Name AS ProjectName,
                   p.Path AS ProjectPath
            FROM Threads t
            INNER JOIN Projects p ON p.Id = t.ProjectId
            WHERE t.Id = @Id",
            new Microsoft.Data.Sqlite.SqliteParameter("@Id", thread.Value.Id))
            .FirstOrDefault();

        if (row == null)
        {
            return Failure($"Thread not found: {normalized}");
        }

        var builder = new StringBuilder();
        builder.AppendLine($"thread: {row["Name"] as string ?? "(thread)"}");
        builder.AppendLine($"id: {row["Id"] as string ?? string.Empty}");
        builder.AppendLine($"project: {row["ProjectName"] as string ?? "(project)"} [{row["ProjectId"] as string ?? string.Empty}]");
        builder.AppendLine($"projectPath: {row["ProjectPath"] as string ?? string.Empty}");
        builder.AppendLine($"stateFile: {row["StateFilePath"] as string ?? string.Empty}");
        builder.AppendLine($"automation: {(Convert.ToInt32(row["IsAutomationEnabled"] ?? 0) == 1 ? "on" : "off")}");
        builder.AppendLine($"createdAt: {row["CreatedAt"] as string ?? string.Empty}");
        builder.AppendLine($"lastModifiedAt: {row["LastModifiedAt"] as string ?? string.Empty}");

        return Success(builder.ToString().TrimEnd());
    }

    private RemoteCommandResult CreateThread(string argument)
    {
        var normalizedArgument = (argument ?? string.Empty).Trim();
        var jsonOutput = false;
        if (!string.IsNullOrWhiteSpace(normalizedArgument))
        {
            var parts = SplitCommand(normalizedArgument);
            if (parts.Remove("--json"))
            {
                jsonOutput = true;
                normalizedArgument = string.Join(' ', parts).Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(normalizedArgument))
        {
            return Failure("Usage: thread new <project> [--json]");
        }

        var project = ResolveProject(normalizedArgument);
        if (project == null)
        {
            return Failure($"Project not found: {normalizedArgument}");
        }

        var threadId = Guid.NewGuid().ToString();
        var stateFilePath = Path.Combine("projects", project.Value.Id, $"{threadId}.json");
        var now = DateTime.UtcNow;
        var threadName = $"Chat {DateTime.Now:MMM dd, HH:mm}";

        var db = ConfigDatabase.Instance;
        db.SaveThread(threadId, project.Value.Id, threadName, stateFilePath, false, now, now);
        var projectRow = db.Query("SELECT Path FROM Projects WHERE Id = @ProjectId LIMIT 1",
                new Microsoft.Data.Sqlite.SqliteParameter("@ProjectId", project.Value.Id))
            .FirstOrDefault();
        var projectPath = projectRow?["Path"] as string ?? string.Empty;
        db.SaveProject(project.Value.Id, project.Value.Name, projectPath);
        SystemEvents.RaiseProjectTreeChanged();

        var descriptor = new RemoteThreadDescriptor
        {
            Id = threadId,
            Name = threadName,
            ProjectId = project.Value.Id,
            ProjectName = project.Value.Name,
            ProjectPath = projectPath,
            AutomationEnabled = false,
            LastModifiedAt = now.ToString("O")
        };

        if (jsonOutput)
        {
            return Success(JsonSerializer.Serialize(descriptor));
        }

        return Success($"Created thread '{threadName}' in project '{project.Value.Name}'.");
    }

    private RemoteCommandResult DescribeConversation(string argument)
    {
        var normalizedArgument = (argument ?? string.Empty).Trim();
        var jsonOutput = false;
        if (!string.IsNullOrWhiteSpace(normalizedArgument))
        {
            var parts = SplitCommand(normalizedArgument);
            if (parts.Remove("--json"))
            {
                jsonOutput = true;
                normalizedArgument = string.Join(' ', parts).Trim();
            }
        }

        var target = ResolveConversationTarget(normalizedArgument);
        if (target == null)
        {
            return Failure("Usage: conversation <thread-id|thread-name|state-file|workspace> [--json]");
        }

        var row = ConfigDatabase.Instance.Query(
            "SELECT State, UpdatedAt FROM ConversationState WHERE Id = @Id",
            new Microsoft.Data.Sqlite.SqliteParameter("@Id", target.Value.StateId))
            .FirstOrDefault();

        if (row == null || row["State"] is not string json || string.IsNullOrWhiteSpace(json))
        {
            return Failure($"No saved conversation found for {target.Value.DisplayName}.");
        }

        ConversationState? state;
        try
        {
            state = JsonSerializer.Deserialize<ConversationState>(json);
        }
        catch (Exception ex)
        {
            return Failure($"Failed to parse saved conversation: {ex.Message}");
        }

        // The blob and the normalized message rows are written by different
        // savers, and only the rows carry attachments - so a conversation read
        // from the blob alone comes back without its images. The rows are the
        // richer copy; prefer them when they hold the same conversation.
        try
        {
            // This method is synchronous and already does its database work that
            // way; the loader is I/O over the same connection.
            var normalized = new ConversationPersistenceService(target.Value.StateId)
                .LoadStateAsync().GetAwaiter().GetResult();
            if (normalized is not null
                && normalized.Messages.Count == (state?.Messages.Count ?? -1)
                && normalized.Messages.Any(m => m.Attachments.Count > 0))
            {
                state = normalized;
            }
        }
        catch (Exception ex)
        {
            // The blob is still perfectly usable; this only adds attachments.
            AutomatonDebug.LogWarning($"[Conversation] Could not read normalized messages for {target.Value.StateId}: {ex.Message}");
        }

        if (state == null)
        {
            return Failure($"Saved conversation for {target.Value.DisplayName} was empty.");
        }

        if (jsonOutput)
        {
            var transcript = new RemoteConversationTranscript
            {
                DisplayName = target.Value.DisplayName,
                Revision = state.Revision,
                StateId = target.Value.StateId,
                SessionId = state.SessionId,
                Directory = state.Directory,
                Worktree = state.Worktree,
                LastSavedAt = state.LastSavedAt.ToString("O"),
                UseRolesEnabled = state.UseRolesEnabled,
                ShowThinkingEnabled = state.ShowThinkingEnabled,
                ShowToolCallsEnabled = state.ShowToolCallsEnabled,
                CollapseThinkingEnabled = state.CollapseThinkingEnabled,
                CollapseToolCallsEnabled = state.CollapseToolCallsEnabled,
                SelectedProviderKey = state.SelectedProviderKey,
                SelectedModelId = state.SelectedModelId,
                ReasoningEffort = state.ReasoningEffort,
                IsProcessing = state.IsProcessing,
                StatusText = state.StatusText,
                ContextUsage = RemoteConversationTranscript.BuildContextUsage(state.Messages ?? [], state.CompressionSettings),
                AvailableModels = BuildRemoteModelOptions(),
                TotalMessageCount = state.Messages?.Count ?? 0,
                Messages = (state.Messages ?? [])
                    .Where(message => message != null)
                    .Select(message => new RemoteConversationTranscriptMessage
                    {
                        Id = message.Id ?? string.Empty,
                        Role = message.Role ?? string.Empty,
                        Content = message.Content ?? string.Empty,
                        Parts = message.Parts ?? [],
                        // Metadata only; the bytes stay in the attachment store.
                        Attachments = RemoteConversationTranscriptMessage.Describe(message.Attachments)
                    })
                    .ToList()
            };

            return Success(JsonSerializer.Serialize(transcript));
        }

        var builder = new StringBuilder();
        builder.AppendLine($"conversation: {target.Value.DisplayName}");
        builder.AppendLine($"stateId: {target.Value.StateId}");
        var stateMessages = state.Messages ?? [];
        builder.AppendLine($"messages: {stateMessages.Count}");
        builder.AppendLine($"directory: {state.Directory}");
        builder.AppendLine($"lastSavedAt: {state.LastSavedAt:O}");
        builder.AppendLine();
        builder.AppendLine("recent:");

        var recentMessages = stateMessages
            .Where(message => message != null)
            .Where(message => message.Role is "user" or "assistant" or "tool")
            .TakeLast(6)
            .ToList();

        if (recentMessages.Count == 0)
        {
            builder.AppendLine("(no recent messages)");
        }
        else
        {
            foreach (var message in recentMessages)
            {
                builder.AppendLine($"{message.Role}: {SummarizeMessage(message)}");
            }
        }

        return Success(builder.ToString().TrimEnd());
    }

    private static List<RemoteConversationModelOption> BuildRemoteModelOptions()
    {
        try
        {
            var config = new ConfigService().LoadOrCreateConfig();
            if (config.Providers == null || !config.Providers.Values.Any(provider => provider.Enabled))
            {
                return [];
            }

            var defaultSelection = ResolveDefaultModelSelection(config);
            var options = new List<RemoteConversationModelOption>
            {
                new()
                {
                    ProviderKey = null,
                    ModelId = null,
                    Label = $"Default ({defaultSelection.ProviderKey}: {defaultSelection.ModelId})",
                    IsDefault = true
                }
            };

            foreach (var provider in config.Providers)
            {
                if (!provider.Value.Enabled)
                {
                    continue;
                }

                var modelId = ResolveProviderModelId(config, provider.Key, provider.Value);
                if (string.Equals(provider.Key, defaultSelection.ProviderKey, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(modelId, defaultSelection.ModelId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                options.Add(new RemoteConversationModelOption
                {
                    ProviderKey = provider.Key,
                    ModelId = modelId,
                    Label = $"{provider.Key}: {modelId}",
                    IsDefault = false
                });
            }

            return options;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"DefaultRemoteCommandHandler.BuildRemoteModelOptions: failed to load config - {ex.Message}");
            return [];
        }
    }

    private static (string ProviderKey, string ModelId) ResolveDefaultModelSelection(AppConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.DefaultProvider) &&
            config.Providers.TryGetValue(config.DefaultProvider, out var defaultProviderConfig) &&
            defaultProviderConfig.Enabled)
        {
            return (config.DefaultProvider, ResolveProviderModelId(config, config.DefaultProvider, defaultProviderConfig));
        }

        var firstEnabled = config.Providers.First(provider => provider.Value.Enabled);
        return (firstEnabled.Key, ResolveProviderModelId(config, firstEnabled.Key, firstEnabled.Value));
    }

    private static string ResolveProviderModelId(AppConfig config, string providerKey, ProviderConfig providerConfig)
    {
        if (!string.IsNullOrWhiteSpace(providerConfig.DefaultModel))
        {
            return providerConfig.DefaultModel.Trim();
        }

        if (string.Equals(providerKey, config.DefaultProvider, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(config.Llm.Model))
        {
            return config.Llm.Model.Trim();
        }

        return "unknown";
    }

    private async Task<RemoteCommandResult> SendConversationMessageAsync(string argument, CancellationToken cancellationToken)
    {
        if (_remoteConversationService == null)
        {
            return Failure("Remote chat is not available on this device.");
        }

        var parts = SplitCommand(argument ?? string.Empty);
        var jsonOutput = parts.Remove("--json");
        var base64Index = parts.FindIndex(part => string.Equals(part, "--base64", StringComparison.OrdinalIgnoreCase));
        if (base64Index <= 0 || base64Index >= parts.Count - 1)
        {
            return Failure("Usage: conversation-send <thread> --base64 <message> [--json]");
        }

        var targetText = string.Join(' ', parts.Take(base64Index)).Trim();
        if (string.IsNullOrWhiteSpace(targetText))
        {
            return Failure("Usage: conversation-send <thread> --base64 <message> [--json]");
        }

        string userMessage;
        try
        {
            userMessage = Encoding.UTF8.GetString(Convert.FromBase64String(parts[base64Index + 1]));
        }
        catch (FormatException)
        {
            return Failure("conversation-send expected a base64-encoded message payload.");
        }

        if (string.IsNullOrWhiteSpace(userMessage))
        {
            return Failure("conversation-send requires a non-empty message.");
        }

        var target = ResolveConversationTarget(targetText);
        if (target == null)
        {
            return Failure($"Conversation target not found: {targetText}");
        }

        try
        {
            var transcript = await _remoteConversationService.SendMessageAsync(
                target.Value.StateId,
                target.Value.DisplayName,
                _workingDirectory,
                userMessage,
                cancellationToken);

            return jsonOutput
                ? Success(JsonSerializer.Serialize(transcript))
                : Success($"Sent message to {transcript.DisplayName}.");
        }
        catch (Exception ex)
        {
            return Failure($"Remote chat failed: {ex.Message}");
        }
    }

    private RemoteCommandResult ClearConversation(string argument)
    {
        if (_remoteConversationService == null)
        {
            return Failure("Remote chat is not available on this device.");
        }

        var targetText = (argument ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(targetText))
        {
            return Failure("Usage: conversation-clear <thread|workspace>");
        }

        var target = ResolveConversationTarget(targetText);
        if (target == null)
        {
            return Failure($"Conversation target not found: {targetText}");
        }

        try
        {
            _remoteConversationService.ClearConversation(target.Value.StateId);
            return Success($"Cleared conversation: {target.Value.DisplayName}");
        }
        catch (Exception ex)
        {
            return Failure($"Failed to clear conversation: {ex.Message}");
        }
    }

    private async Task<RemoteCommandResult> DescribeAutomationAsync(string argument, CancellationToken cancellationToken)
    {
        if (_automatonControlService == null)
        {
            return Failure("Automation control is not available on this device.");
        }

        var subcommand = (argument ?? string.Empty).Trim().ToLowerInvariant();
        return subcommand switch
        {
            "" => DescribeAutomationStatus(),
            "status" => DescribeAutomationStatus(),
            "start" => await StartAutomationAsync(cancellationToken),
            "stop" => await StopAutomationAsync(cancellationToken),
            _ => Failure("Usage: automation [start|stop]")
        };
    }

    private RemoteCommandResult DescribeAutomationStatus()
    {
        var status = _automatonControlService!.GetStatus();
        var builder = new StringBuilder();
        builder.AppendLine($"running: {status.IsRunning}");
        builder.AppendLine($"directory: {status.Directory}");
        builder.AppendLine($"startedAt: {FormatTimestamp(status.StartedAt)}");
        builder.AppendLine($"lastIterationAt: {FormatTimestamp(status.LastIterationAt)}");
        builder.AppendLine($"nextIterationAt: {FormatTimestamp(status.NextIterationAt)}");
        builder.AppendLine($"iterationInFlight: {status.IsIterationInFlight}");
        if (!string.IsNullOrWhiteSpace(status.LastError))
        {
            builder.AppendLine($"lastError: {status.LastError}");
        }

        return Success(builder.ToString().TrimEnd());
    }

    private async Task<RemoteCommandResult> StartAutomationAsync(CancellationToken cancellationToken)
    {
        var context = new ToolContext
        {
            SessionId = Guid.NewGuid().ToString(),
            MessageId = Guid.NewGuid().ToString(),
            Agent = "remote-device",
            Directory = _workingDirectory,
            Worktree = _workingDirectory,
            CancellationToken = cancellationToken
        };

        var result = await _automatonControlService!.StartAsync(context, cancellationToken);
        return result.Success ? Success(result.Message) : Failure(result.Message);
    }

    private async Task<RemoteCommandResult> StopAutomationAsync(CancellationToken cancellationToken)
    {
        var result = await _automatonControlService!.StopAsync(cancellationToken);
        return result.Success ? Success(result.Message) : Failure(result.Message);
    }

    private RemoteCommandResult SetThreadAutomation(string argument)
    {
        var parts = SplitCommand(argument ?? string.Empty);
        if (parts.Count < 2)
        {
            return Failure("Usage: thread automation <thread> <on|off>");
        }

        var mode = parts[^1].ToLowerInvariant();
        if (mode is not ("on" or "off"))
        {
            return Failure("Usage: thread automation <thread> <on|off>");
        }

        var target = string.Join(' ', parts.Take(parts.Count - 1)).Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            return Failure("Usage: thread automation <thread> <on|off>");
        }

        var thread = ResolveThread(target);
        if (thread == null)
        {
            return Failure($"Thread not found: {target}");
        }

        var enabled = mode == "on";
        ConfigDatabase.Instance.Execute(@"
            UPDATE Threads
            SET IsAutomationEnabled = @Enabled,
                LastModifiedAt = @LastModifiedAt
            WHERE Id = @Id",
            new Microsoft.Data.Sqlite.SqliteParameter("@Enabled", enabled ? 1 : 0),
            new Microsoft.Data.Sqlite.SqliteParameter("@LastModifiedAt", DateTime.UtcNow.ToString("O")),
            new Microsoft.Data.Sqlite.SqliteParameter("@Id", thread.Value.Id));

        SystemEvents.RaiseProjectTreeChanged();
        return Success($"Thread '{thread.Value.Name}' automation is now {(enabled ? "on" : "off")}.");
    }

    private async Task<RemoteCommandResult> ListDirectoryAsync(string argument, CancellationToken cancellationToken)
    {
        var resolved = await ResolvePathAsync(string.IsNullOrWhiteSpace(argument) ? "." : argument, requireExisting: true, requireFile: false, cancellationToken).ConfigureAwait(false);
        if (!resolved.Success)
        {
            return resolved;
        }

        var path = resolved.Output;

        var entries = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Directory.EnumerateFileSystemEntries(path)
                .OrderBy(entry => entry, StringComparer.OrdinalIgnoreCase)
                .Take(MaxListEntries + 1)
                .ToList();
        }, cancellationToken).ConfigureAwait(false);

        if (entries.Count == 0)
        {
            return Success("(empty)");
        }

        var builder = new StringBuilder();
        foreach (var entry in entries.Take(MaxListEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            var marker = Directory.Exists(entry) ? "/" : string.Empty;
            builder.AppendLine($"{name}{marker}");
        }

        if (entries.Count > MaxListEntries)
        {
            builder.AppendLine($"... truncated to {MaxListEntries} entries");
        }

        return Success(builder.ToString().TrimEnd());
    }

    private async Task<RemoteCommandResult> ReadFileAsync(string argument, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            return Failure("Usage: cat <path>");
        }

        var resolved = await ResolvePathAsync(argument, requireExisting: true, requireFile: true, cancellationToken).ConfigureAwait(false);
        if (!resolved.Success)
        {
            return resolved;
        }

        var path = resolved.Output;

        // Use async file read to avoid blocking
        var (buffer, bytes, fileLength) = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            
            var fileInfo = new FileInfo(path);
            if (!fileInfo.Exists)
            {
                throw new FileNotFoundException($"File not found: {argument}");
            }

            var length = (int)Math.Min(fileInfo.Length, MaxFileBytes);
            var buf = new byte[length];
            
            // Read synchronously but wrapped in Task.Run for proper async semantics
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                FileOptions.SequentialScan);
            
            var bytesRead = stream.Read(buf, 0, length);
            return (buf, bytesRead, fileInfo.Length);
        }, cancellationToken).ConfigureAwait(false);

        var text = Encoding.UTF8.GetString(buffer, 0, bytes);

        if (fileLength > MaxFileBytes)
        {
            text += $"{Environment.NewLine}... truncated to {MaxFileBytes} bytes";
        }

        return Success(text);
    }

    /// <summary>
    /// Resolves a path asynchronously with proper cancellation support.
    /// Offloads synchronous file system checks to the thread pool.
    /// </summary>
    private async Task<RemoteCommandResult> ResolvePathAsync(string pathText, bool requireExisting, bool requireFile, CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            
            try
            {
                var candidate = string.IsNullOrWhiteSpace(pathText) ? _workingDirectory : pathText.Trim();
                var combined = Path.IsPathRooted(candidate)
                    ? Path.GetFullPath(candidate)
                    : Path.GetFullPath(Path.Combine(_workingDirectory, candidate));

                if (!combined.StartsWith(_workingDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    return Failure("Path is outside the device working directory.");
                }

                if (requireExisting)
                {
                    var exists = requireFile ? File.Exists(combined) : Directory.Exists(combined) || File.Exists(combined);
                    if (!exists)
                    {
                        return Failure("Path not found.");
                    }
                }

                return Success(combined);
            }
            catch (Exception ex)
            {
                return Failure($"Invalid path: {ex.Message}");
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Synchronous path resolution - provided for backward compatibility.
    /// Prefer ResolvePathAsync for async contexts.
    /// </summary>
    private RemoteCommandResult ResolvePath(string pathText, bool requireExisting, bool requireFile)
    {
        try
        {
            var candidate = string.IsNullOrWhiteSpace(pathText) ? _workingDirectory : pathText.Trim();
            var combined = Path.IsPathRooted(candidate)
                ? Path.GetFullPath(candidate)
                : Path.GetFullPath(Path.Combine(_workingDirectory, candidate));

            if (!combined.StartsWith(_workingDirectory, StringComparison.OrdinalIgnoreCase))
            {
                return Failure("Path is outside the device working directory.");
            }

            if (requireExisting)
            {
                var exists = requireFile ? File.Exists(combined) : Directory.Exists(combined) || File.Exists(combined);
                if (!exists)
                {
                    return Failure("Path not found.");
                }
            }

            return Success(combined);
        }
        catch (Exception ex)
        {
            return Failure($"Invalid path: {ex.Message}");
        }
    }

    private static List<string> SplitCommand(string text)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        foreach (var ch in text)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            parts.Add(current.ToString());
        }

        return parts;
    }

    private static RemoteCommandResult Success(string output)
    {
        return new RemoteCommandResult
        {
            Success = true,
            Output = output
        };
    }

    private static RemoteCommandResult Failure(string output)
    {
        return new RemoteCommandResult
        {
            Success = false,
            Output = output
        };
    }

    private static (string Id, string Name)? ResolveProject(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            return null;
        }

        var normalized = argument.Trim();
        var db = ConfigDatabase.Instance;
        var rows = db.Query(@"
            SELECT Id, Name
            FROM Projects
            WHERE Id = @Exact
               OR lower(Name) = lower(@Exact)
               OR lower(Name) LIKE lower(@Like)
            ORDER BY UpdatedAt DESC",
            new Microsoft.Data.Sqlite.SqliteParameter("@Exact", normalized),
            new Microsoft.Data.Sqlite.SqliteParameter("@Like", $"%{normalized}%"));

        var match = rows.FirstOrDefault();
        if (match == null)
        {
            return null;
        }

        return (match["Id"] as string ?? string.Empty, match["Name"] as string ?? string.Empty);
    }

    private static (string Id, string Name)? ResolveThread(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            return null;
        }

        var normalized = argument.Trim();
        var db = ConfigDatabase.Instance;
        var rows = db.Query(@"
            SELECT t.Id, t.Name
            FROM Threads t
            WHERE t.Id = @Exact
               OR lower(t.Name) = lower(@Exact)
               OR lower(t.StateFilePath) = lower(@Exact)
               OR lower(t.Name) LIKE lower(@Like)
            ORDER BY t.LastModifiedAt DESC",
            new Microsoft.Data.Sqlite.SqliteParameter("@Exact", normalized),
            new Microsoft.Data.Sqlite.SqliteParameter("@Like", $"%{normalized}%"));

        var match = rows.FirstOrDefault();
        if (match == null)
        {
            return null;
        }

        return (match["Id"] as string ?? string.Empty, match["Name"] as string ?? string.Empty);
    }

    private static (string StateId, string DisplayName)? ResolveConversationTarget(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            return null;
        }

        var normalized = argument.Trim();
        if (string.Equals(normalized, "workspace", StringComparison.OrdinalIgnoreCase))
        {
            return ("desktop_default", "workspace");
        }

        var db = ConfigDatabase.Instance;
        var threadMatch = db.Query(@"
            SELECT t.Name, t.StateFilePath, p.Name AS ProjectName
            FROM Threads t
            INNER JOIN Projects p ON p.Id = t.ProjectId
            WHERE t.Id = @Exact
               OR lower(t.Name) = lower(@Exact)
               OR lower(t.StateFilePath) = lower(@Exact)
               OR lower(t.Name) LIKE lower(@Like)
            ORDER BY t.LastModifiedAt DESC",
            new Microsoft.Data.Sqlite.SqliteParameter("@Exact", normalized),
            new Microsoft.Data.Sqlite.SqliteParameter("@Like", $"%{normalized}%"))
            .FirstOrDefault();

        if (threadMatch != null)
        {
            var projectName = threadMatch["ProjectName"] as string ?? "project";
            var threadName = threadMatch["Name"] as string ?? "thread";
            var stateFilePath = threadMatch["StateFilePath"] as string ?? string.Empty;
            return (stateFilePath, $"{projectName} :: {threadName}");
        }

        var conversationMatch = db.Query(
            "SELECT Id FROM ConversationState WHERE Id = @Id",
            new Microsoft.Data.Sqlite.SqliteParameter("@Id", normalized))
            .FirstOrDefault();

        return conversationMatch == null
            ? null
            : (conversationMatch["Id"] as string ?? normalized, normalized);
    }

    private static string SummarizeMessage(Message message)
    {
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            return TruncateSingleLine(message.Content, 160);
        }

        var reasoning = (message.Parts ?? []).FirstOrDefault(part => part.Type == "reasoning" && !string.IsNullOrWhiteSpace(part.Text))?.Text;
        if (!string.IsNullOrWhiteSpace(reasoning))
        {
            return TruncateSingleLine(reasoning, 160);
        }

        var tool = (message.Parts ?? []).FirstOrDefault(part => part.Type == "tool");
        if (tool != null)
        {
            var toolName = tool.Tool ?? "tool";
            var output = tool.State?.Output ?? tool.State?.Error ?? tool.State?.Title ?? "tool activity";
            return $"{toolName}: {TruncateSingleLine(output, 140)}";
        }

        return "(empty)";
    }

    private static string TruncateSingleLine(string? text, int length)
    {
        var normalized = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        if (normalized.Length <= length)
        {
            return normalized;
        }

        return normalized[..length] + "...";
    }

    private static string FormatTimestamp(DateTimeOffset? value)
    {
        return value?.ToString("O") ?? "(none)";
    }
}
