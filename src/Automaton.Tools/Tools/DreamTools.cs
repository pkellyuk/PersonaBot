using System.Text;
using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

/// <summary>
/// Tool for writing a dream mirror conversation. A mirror is a curated version of a source
/// chat, keyed on the source SessionId. Writing the same sourceSessionId twice updates the
/// existing mirror — there is one mirror per source conversation.
/// </summary>
public class DreamWriteTool : BaseTool<DreamWriteToolParameters>
{
    public override string Id => "dream_write";

    public override string Description =>
        "Writes a dream mirror for a source conversation. The mirror is a curated, fact-rich " +
        "version of the source conversation — consolidated, reconciled with related conversations, " +
        "with stale content forgotten. Keyed by the source conversation's SessionId; calling " +
        "again with the same sourceSessionId replaces the existing mirror. Use during a dream " +
        "session after reading the source with get_conversation and cross-referencing with remember.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["sourceSessionId"] = Property("string",
                "The SessionId of the source conversation being curated. The mirror is keyed on this value."),
            ["title"] = Property("string",
                "Short title for the mirror (e.g. the topic being curated). Used in dream_list output."),
            ["messages"] = new JsonSchemaProperty
            {
                Type = "array",
                Description = "Ordered list of curated messages. Each message has 'role' (user/assistant/system) and 'content'.",
                Items = new JsonSchema
                {
                    Type = "object",
                    Properties = new Dictionary<string, JsonSchemaProperty>
                    {
                        ["role"] = Property("string", "Message role: user, assistant, or system."),
                        ["content"] = Property("string", "Message content.")
                    },
                    Required = new List<string> { "role", "content" },
                    AdditionalProperties = false
                }
            }
        },
        new List<string> { "sourceSessionId", "title", "messages" });

    protected override Task<ToolResult> ExecuteInternalAsync(DreamWriteToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        AutomatonDebug.Log($"DreamWriteTool.ExecuteInternalAsync: Entry - sourceSessionId={parameters.SourceSessionId}, title={parameters.Title}, messageCount={parameters.Messages?.Count ?? 0}");

        if (string.IsNullOrWhiteSpace(parameters.SourceSessionId))
        {
            throw new ArgumentException("sourceSessionId is required");
        }

        if (parameters.Messages == null || parameters.Messages.Count == 0)
        {
            throw new ArgumentException("messages must contain at least one entry");
        }

        var projectFilter = context.ProjectPath ?? context.ProjectId;
        var mirrorMessages = parameters.Messages.Select(m => new DreamMirrorMessage
        {
            Id = Guid.NewGuid().ToString(),
            Role = string.IsNullOrWhiteSpace(m.Role) ? "assistant" : m.Role,
            Content = m.Content ?? string.Empty
        }).ToList();

        var ok = DreamMirrorStore.WriteMirror(
            parameters.SourceSessionId,
            parameters.Title ?? string.Empty,
            projectFilter,
            mirrorMessages);

        if (!ok)
        {
            AutomatonDebug.LogError($"DreamWriteTool.ExecuteInternalAsync: Mirror write failed for {parameters.SourceSessionId}");
            return Task.FromResult(new ToolResult
            {
                Title = "Mirror write failed",
                Output = $"Failed to write mirror for source SessionId {parameters.SourceSessionId}. See log for details.",
                Metadata = new Dictionary<string, object>
                {
                    ["sourceSessionId"] = parameters.SourceSessionId,
                    ["success"] = false
                }
            });
        }

        AutomatonDebug.Log($"DreamWriteTool.ExecuteInternalAsync: Exit - mirror written");

        return Task.FromResult(new ToolResult
        {
            Title = $"Mirror written ({mirrorMessages.Count} messages)",
            Output = $"Wrote dream mirror for source SessionId {parameters.SourceSessionId} with {mirrorMessages.Count} curated message(s).\n" +
                     $"Title: {parameters.Title}\n" +
                     "The mirror is indexed for retrieval via remember(source=\"dreams\").",
            Metadata = new Dictionary<string, object>
            {
                ["sourceSessionId"] = parameters.SourceSessionId,
                ["title"] = parameters.Title ?? string.Empty,
                ["messageCount"] = mirrorMessages.Count,
                ["success"] = true
            }
        });
    }
}

/// <summary>
/// Tool for reading an existing dream mirror so it can be refined.
/// </summary>
public class DreamReadTool : BaseTool<DreamReadToolParameters>
{
    public override string Id => "dream_read";

    public override string Description =>
        "Reads an existing dream mirror by source SessionId. Returns the full curated message list " +
        "so it can be refined. Returns a 'no mirror exists' result if none has been written yet.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["sourceSessionId"] = Property("string",
                "The SessionId of the source conversation whose mirror should be retrieved.")
        },
        new List<string> { "sourceSessionId" });

    protected override Task<ToolResult> ExecuteInternalAsync(DreamReadToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        AutomatonDebug.Log($"DreamReadTool.ExecuteInternalAsync: Entry - sourceSessionId={parameters.SourceSessionId}");

        if (string.IsNullOrWhiteSpace(parameters.SourceSessionId))
        {
            throw new ArgumentException("sourceSessionId is required");
        }

        var mirror = DreamMirrorStore.ReadMirror(parameters.SourceSessionId);

        if (mirror == null)
        {
            AutomatonDebug.Log("DreamReadTool.ExecuteInternalAsync: Exit - no mirror exists yet");
            return Task.FromResult(new ToolResult
            {
                Title = "No mirror exists yet",
                Output = $"No dream mirror has been written for source SessionId {parameters.SourceSessionId}. " +
                         "You can create one with dream_write.",
                Metadata = new Dictionary<string, object>
                {
                    ["sourceSessionId"] = parameters.SourceSessionId,
                    ["found"] = false
                }
            });
        }

        var output = new StringBuilder();
        output.AppendLine($"Mirror for source SessionId: {mirror.SourceSessionId}");
        output.AppendLine($"Title: {mirror.Title}");
        output.AppendLine($"Updated: {mirror.UpdatedAt}");
        output.AppendLine($"Iterations: {mirror.IterationCount} (this mirror has been curated {mirror.IterationCount} time(s))");
        output.AppendLine($"Last dreamed: {(string.IsNullOrEmpty(mirror.LastDreamedAt) ? "never" : mirror.LastDreamedAt)}");
        output.AppendLine($"Messages: {mirror.Messages.Count}");
        output.AppendLine();

        for (int i = 0; i < mirror.Messages.Count; i++)
        {
            var msg = mirror.Messages[i];
            output.AppendLine($"--- Message {i + 1} [{msg.Role}] ---");
            output.AppendLine(msg.Content);
            output.AppendLine();
        }

        AutomatonDebug.Log($"DreamReadTool.ExecuteInternalAsync: Exit - returned {mirror.Messages.Count} messages");

        return Task.FromResult(new ToolResult
        {
            Title = $"Mirror ({mirror.Messages.Count} messages)",
            Output = output.ToString(),
            Metadata = new Dictionary<string, object>
            {
                ["sourceSessionId"] = mirror.SourceSessionId,
                ["title"] = mirror.Title,
                ["updatedAt"] = mirror.UpdatedAt,
                ["iterationCount"] = mirror.IterationCount,
                ["lastDreamedAt"] = mirror.LastDreamedAt,
                ["found"] = true,
                ["messages"] = mirror.Messages.Select(m => new
                {
                    role = m.Role,
                    content = m.Content
                }).ToList()
            }
        });
    }
}

/// <summary>
/// Tool for listing existing dream mirrors so the LLM can see what's already curated.
/// </summary>
public class DreamListTool : BaseTool<DreamListToolParameters>
{
    public override string Id => "dream_list";

    public override string Description =>
        "Lists existing dream mirrors, most recently updated first. Use this at the start of a " +
        "dream session to see what's already been curated, so you can refine existing mirrors " +
        "rather than always creating new ones. Results are filtered to the current project by default.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["limit"] = new JsonSchemaProperty
            {
                Type = "integer",
                Description = "Maximum number of mirrors to return. Defaults to 50.",
                Minimum = 1,
                Maximum = 500
            },
            ["allProjects"] = Property("boolean",
                "If true, list mirrors across all projects (default false — filter to current project).")
        },
        new List<string>());

    protected override Task<ToolResult> ExecuteInternalAsync(DreamListToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log($"DreamListTool.ExecuteInternalAsync: Entry - limit={parameters?.Limit}, allProjects={parameters?.AllProjects}");

        var limit = parameters?.Limit ?? 50;
        var projectFilter = parameters?.AllProjects == true
            ? null
            : context.ProjectPath ?? context.ProjectId;

        var mirrors = DreamMirrorStore.ListMirrors(projectFilter, limit);

        var output = new StringBuilder();
        if (mirrors.Count == 0)
        {
            output.AppendLine("No dream mirrors found.");
            if (!string.IsNullOrEmpty(projectFilter))
            {
                output.AppendLine("(Filtered to current project. Pass allProjects=true to list across all projects.)");
            }
        }
        else
        {
            output.AppendLine($"Found {mirrors.Count} dream mirror(s):");
            output.AppendLine();

            for (int i = 0; i < mirrors.Count; i++)
            {
                var mirror = mirrors[i];
                output.AppendLine($"{i + 1}. {mirror.Title}");
                output.AppendLine($"   Source SessionId: {mirror.SourceSessionId}");
                if (!string.IsNullOrEmpty(mirror.ProjectId))
                {
                    output.AppendLine($"   Project: {mirror.ProjectId}");
                }
                output.AppendLine($"   Iterations: {mirror.IterationCount}");
                output.AppendLine($"   Last dreamed: {(string.IsNullOrEmpty(mirror.LastDreamedAt) ? "never" : mirror.LastDreamedAt)}");
                output.AppendLine($"   Updated: {mirror.UpdatedAt}");
                output.AppendLine();
            }

            output.AppendLine("Tip: prefer mirrors with low IterationCount or stale LastDreamedAt when picking what to refine next.");
        }

        AutomatonDebug.Log($"DreamListTool.ExecuteInternalAsync: Exit - returned {mirrors.Count} mirrors");

        return Task.FromResult(new ToolResult
        {
            Title = $"{mirrors.Count} mirror(s)",
            Output = output.ToString(),
            Metadata = new Dictionary<string, object>
            {
                ["count"] = mirrors.Count,
                ["projectFilter"] = projectFilter ?? string.Empty,
                ["mirrors"] = mirrors.Select(m => new
                {
                    sourceSessionId = m.SourceSessionId,
                    title = m.Title,
                    projectId = m.ProjectId,
                    updatedAt = m.UpdatedAt,
                    iterationCount = m.IterationCount,
                    lastDreamedAt = m.LastDreamedAt
                }).ToList()
            }
        });
    }
}
