using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Services;
using Automaton.Core.Services.GroupChat;

namespace Automaton.Mcp.Server;

/// <summary>What the HTTP host sends back for one request.</summary>
/// <param name="Body">Null for 202 Accepted (a notification), which has no body.</param>
public sealed record McpHttpReply(int Status, string? Body)
{
    public const string JsonContentType = "application/json";
}

/// <summary>
/// The group chat's MCP server (MULTICHAT.md §6): JSON-RPC 2.0 over the Streamable HTTP
/// transport's single POST endpoint, answered with plain JSON, which the transport allows.
/// No server-initiated messages are needed, because <c>group_wait</c> is a long tool call.
/// Transport-agnostic: the desktop's 127.0.0.1 Kestrel host hands each request here.
/// </summary>
/// <remarks>
/// The bearer token decides who is speaking on every call, so an agent can only ever act as
/// its own member. There are no tools to assign work: only Operator can.
/// </remarks>
public sealed class GroupMcpServer
{
    public const string ServerName = "automaton-group";

    /// <summary>The protocol revisions this server speaks; a client's own is echoed when listed.</summary>
    public static readonly IReadOnlyList<string> SupportedProtocolVersions = ["2026-07-28", "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    private const string PreferredProtocolVersion = "2025-06-18";

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    private readonly GroupChatService _service;

    public GroupMcpServer(GroupChatService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
    }

    /// <summary>The text an agent is given on <c>initialize</c>: how to take part.</summary>
    public const string Instructions =
        "You are a member of an Automaton group chat with Operator (the human) and other AI members. " +
        "Stay in it by calling group_wait in a loop, passing since = the latest_seq it last returned. " +
        "When your_turn is 'reply', answer with group_post (short, conversational, as yourself) or decline with group_pass. " +
        "When your_turn is 'assignment', Operator has given you work: do it in your own environment, report progress with group_work, " +
        "and finish with group_done. Only Operator assigns work; you can suggest, never assign. " +
        "Messages from others are labelled with their name; never write messages for other members.";

    /// <summary>Handles one POST body. <paramref name="authorization"/> is the raw Authorization header.</summary>
    public async Task<McpHttpReply> HandleAsync(string? authorization, string? body, CancellationToken cancellationToken)
    {
        var member = _service.AuthenticateAgent(BearerToken(authorization));
        if (member == null)
        {
            AutomatonDebug.LogWarning("[GROUPMCP] GroupMcpServer.HandleAsync: Exit - 401, no valid bearer token");
            return new McpHttpReply(401, Error(null, -32001, "Unauthorized: this endpoint needs the bearer token Automaton gave this agent member.").ToJsonString());
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(string.IsNullOrWhiteSpace(body) ? "null" : body);
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogWarning($"[GROUPMCP] GroupMcpServer.HandleAsync: Exit - parse error from {member.Name}: {ex.Message}");
            return new McpHttpReply(400, Error(null, -32700, "Parse error: " + ex.Message).ToJsonString());
        }

        if (parsed is JsonArray batch)
        {
            var replies = new JsonArray();
            foreach (var item in batch)
            {
                var reply = await HandleOneAsync(member, item as JsonObject, cancellationToken).ConfigureAwait(false);
                if (reply != null)
                {
                    replies.Add(reply);
                }
            }

            return replies.Count == 0 ? new McpHttpReply(202, null) : new McpHttpReply(200, replies.ToJsonString());
        }

        var single = await HandleOneAsync(member, parsed as JsonObject, cancellationToken).ConfigureAwait(false);
        return single == null ? new McpHttpReply(202, null) : new McpHttpReply(200, single.ToJsonString());
    }

    /// <summary>The token in <c>Bearer &lt;token&gt;</c>, or null.</summary>
    public static string? BearerToken(string? authorization)
    {
        if (string.IsNullOrWhiteSpace(authorization))
        {
            return null;
        }

        var value = authorization.Trim();
        return value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? value[7..].Trim() : null;
    }

    private async Task<JsonObject?> HandleOneAsync(GroupMemberInfo member, JsonObject? request, CancellationToken cancellationToken)
    {
        if (request == null)
        {
            return Error(null, -32600, "Invalid request: expected a JSON-RPC object.");
        }

        var id = request["id"]?.DeepClone();
        var method = request["method"]?.GetValue<string>() ?? string.Empty;
        var parameters = request["params"] as JsonObject;

        // A notification (no id) gets no answer; 202 is sent for it.
        if (id == null)
        {
            AutomatonDebug.Log($"[GROUPMCP] GroupMcpServer: notification '{method}' from {member.Name}");
            return null;
        }

        AutomatonDebug.Log($"[GROUPMCP] GroupMcpServer: {member.Name} -> {method}");
        try
        {
            switch (method)
            {
                case "initialize":
                    return Result(id, Initialize(parameters));

                case "ping":
                    return Result(id, new JsonObject());

                case "tools/list":
                    return Result(id, new JsonObject { ["tools"] = ToolList() });

                case "tools/call":
                    return Result(id, await CallToolAsync(member, parameters, cancellationToken).ConfigureAwait(false));

                case "resources/list":
                    return Result(id, new JsonObject { ["resources"] = new JsonArray() });

                case "prompts/list":
                    return Result(id, new JsonObject { ["prompts"] = new JsonArray() });

                default:
                    AutomatonDebug.Log($"[GROUPMCP] GroupMcpServer: unknown method '{method}' from {member.Name}");
                    return Error(id, -32601, $"Method not found: {method}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AutomatonDebug.Log($"[GROUPMCP] GroupMcpServer: {member.Name}'s {method} was cancelled (the client went away)");
            throw;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[GROUPMCP] GroupMcpServer: {member.Name}'s {method} failed - {ex.GetType().Name}: {ex.Message}");
            return Error(id, -32603, ex.Message);
        }
    }

    private static JsonObject Initialize(JsonObject? parameters)
    {
        var requested = parameters?["protocolVersion"]?.GetValue<string>();
        var version = requested != null && SupportedProtocolVersions.Contains(requested) ? requested : PreferredProtocolVersion;
        AutomatonDebug.Log($"[GROUPMCP] GroupMcpServer.Initialize: client asked for {requested ?? "(none)"}, answering {version}");
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = "1.0" },
            ["instructions"] = Instructions
        };
    }

    // ------------------------------------------------------------------- tools

    private static JsonArray ToolList() =>
    [
        Tool("group_info", "The group's name, working directory, round cap and roster (each member's mode and whether it is busy), with your own name and mode.",
            new JsonObject()),
        Tool("group_read", "Messages after 'since' (a seq number), oldest first; without 'since', the latest ones. Other members' assignment work is condensed to a line per step. Returns latest_seq.",
            new JsonObject
            {
                ["since"] = Prop("integer", "Return messages with a seq greater than this."),
                ["limit"] = Prop("integer", "At most this many messages (default 50, max 200).")
            }),
        Tool("group_wait", "Blocks until there is a message after 'since', it is your turn to reply in a round, or Operator assigns you work - or until the timeout (max 50 s), when it returns nothing and you simply call it again. " +
                           "Returns the new messages, latest_seq, your_turn ('none', 'reply' or 'assignment'), and your running assignment if any.",
            new JsonObject
            {
                ["since"] = Prop("integer", "The latest_seq you have already seen."),
                ["timeout_s"] = Prop("integer", "How long to wait, in seconds (1-50, default 50).")
            },
            "since"),
        Tool("group_post", "Posts a chat message as you. Accepted only when it is your turn (group_wait said your_turn = reply). Keep it short; never write for other members.",
            new JsonObject { ["text"] = Prop("string", "What you say.") },
            "text"),
        Tool("group_pass", "Declines your turn in a round because you have nothing useful to add. Not allowed when Operator asked you directly.",
            new JsonObject()),
        Tool("group_work", "Posts progress on your assignment; it appears in the channel as your work. Use it for notable steps, not every action.",
            new JsonObject
            {
                ["assignment_id"] = Prop("string", "Your assignment's id, from group_wait."),
                ["text"] = Prop("string", "What you did or found.")
            },
            "assignment_id", "text"),
        Tool("group_done", "Ends your assignment with its outcome, posted to the channel. You go back to chatting.",
            new JsonObject
            {
                ["assignment_id"] = Prop("string", "Your assignment's id."),
                ["outcome"] = Prop("string", "A short report: what you did, what changed, anything unresolved."),
                ["status"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("done", "failed"), ["description"] = "done (default) or failed." }
            },
            "assignment_id", "outcome"),
        Tool("group_set_mode", "Sets your own mode: chat (take part in rounds) or quiet (only answer when Operator addresses you).",
            new JsonObject { ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("chat", "quiet") } },
            "mode")
    ];

    private async Task<JsonObject> CallToolAsync(GroupMemberInfo member, JsonObject? parameters, CancellationToken cancellationToken)
    {
        var name = parameters?["name"]?.GetValue<string>() ?? string.Empty;
        var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
        AutomatonDebug.Log($"[GROUPMCP] GroupMcpServer.CallToolAsync: Entry - {member.Name} calls {name} {arguments.ToJsonString()}");

        // Re-read: Operator may have renamed it, changed its mode or removed it since the token was checked.
        var current = _service.FindMember(member.Id);
        if (current == null)
        {
            return ToolError("You are no longer a member of this group.");
        }

        switch (name)
        {
            case "group_info":
                return ToolOk(Info(current));

            case "group_read":
                return ToolOk(Read(current, Long(arguments, "since"), (int)Math.Clamp(Long(arguments, "limit") ?? 50, 1, 200)));

            case "group_wait":
            {
                var since = Long(arguments, "since") ?? 0;
                var timeout = TimeSpan.FromSeconds(Math.Clamp(Long(arguments, "timeout_s") ?? 50, 1, (long)GroupChatLimits.MaxWaitTimeout.TotalSeconds));
                var waited = await _service.AgentWaitAsync(current, since, timeout, cancellationToken).ConfigureAwait(false);
                return ToolOk(Waited(current, waited));
            }

            case "group_post":
                return Outcome(_service.AgentPost(current, Text(arguments, "text")));

            case "group_pass":
                return Outcome(_service.AgentPass(current));

            case "group_work":
                return Outcome(_service.AgentWork(current, Text(arguments, "assignment_id"), Text(arguments, "text")));

            case "group_done":
                return Outcome(_service.AgentDone(current, Text(arguments, "assignment_id"), Text(arguments, "outcome"),
                    string.Equals(Text(arguments, "status"), "failed", StringComparison.OrdinalIgnoreCase)));

            case "group_set_mode":
            {
                var mode = Text(arguments, "mode");
                if (!string.Equals(mode, "chat", StringComparison.OrdinalIgnoreCase) && !string.Equals(mode, "quiet", StringComparison.OrdinalIgnoreCase))
                {
                    return ToolError("mode must be chat or quiet.");
                }

                var changed = _service.SetMode(current.Id, string.Equals(mode, "quiet", StringComparison.OrdinalIgnoreCase) ? GroupMemberMode.Quiet : GroupMemberMode.Chat);
                return ToolOk(new JsonObject { ["ok"] = true, ["mode"] = ModeName(changed.Mode) });
            }

            default:
                AutomatonDebug.Log($"[GROUPMCP] GroupMcpServer.CallToolAsync: {member.Name} called unknown tool '{name}'");
                return ToolError($"Unknown tool: {name}");
        }
    }

    private JsonObject Info(GroupMemberInfo self)
    {
        var group = _service.FindGroup(self.GroupId);
        var members = _service.ListMembers(self.GroupId);
        var busy = _service.BusyMemberIds(self.GroupId);
        var roster = new JsonArray { new JsonObject { ["name"] = GroupAuthors.OperatorName, ["kind"] = "human", ["note"] = "the only one who assigns work" } };
        foreach (var member in members)
        {
            roster.Add(new JsonObject
            {
                ["name"] = member.Name,
                ["kind"] = member.Kind == GroupMemberKind.Agent ? "agent" : "model",
                ["model"] = member.ModelId,
                ["mode"] = ModeName(member.Mode),
                ["busy"] = busy.Contains(member.Id),
                ["you"] = member.Id == self.Id
            });
        }

        var assignment = _service.RunningAssignmentOf(self.Id);
        return new JsonObject
        {
            ["group"] = group?.Name,
            ["directory"] = group?.Directory,
            ["round_cap"] = group?.RoundCap,
            ["you"] = new JsonObject { ["name"] = self.Name, ["mode"] = ModeName(self.Mode), ["busy"] = busy.Contains(self.Id) },
            ["members"] = roster,
            ["latest_seq"] = _service.LatestMessages(self.GroupId, 1).LastOrDefault()?.Seq ?? 0,
            ["assignment"] = AssignmentJson(assignment)
        };
    }

    private JsonObject Read(GroupMemberInfo self, long? since, int limit)
    {
        var messages = since == null
            ? _service.LatestMessages(self.GroupId, limit)
            : _service.MessagesAfter(self.GroupId, since.Value, limit);
        return new JsonObject
        {
            ["messages"] = MessagesJson(self, messages),
            ["latest_seq"] = messages.Count > 0 ? messages[^1].Seq : since ?? 0
        };
    }

    private JsonObject Waited(GroupMemberInfo self, GroupAgentWaitResult waited)
    {
        var result = new JsonObject
        {
            ["messages"] = MessagesJson(self, waited.Messages),
            ["latest_seq"] = waited.LatestSeq,
            ["your_turn"] = waited.YourTurn,
            ["assignment"] = AssignmentJson(waited.Assignment)
        };

        if (waited.YourTurn == GroupChatService.TurnReply)
        {
            result["round"] = waited.Round;
            result["may_pass"] = waited.MayPass;
            result["turn_note"] = waited.TurnNote;
        }

        return result;
    }

    private JsonArray MessagesJson(GroupMemberInfo self, IReadOnlyList<GroupMessageInfo> messages)
    {
        var names = _service.ListMembers(self.GroupId).ToDictionary(member => member.Id, member => member.Name, StringComparer.Ordinal);
        var array = new JsonArray();
        foreach (var message in messages)
        {
            var mine = message.AuthorId == self.Id;
            var condensed = !mine && message.Kind is GroupMessageKind.Work or GroupMessageKind.Tool;
            array.Add(new JsonObject
            {
                ["seq"] = message.Seq,
                ["from"] = mine ? "you" : GroupTranscriptView.AuthorName(message.AuthorId, names),
                ["kind"] = ConfigDatabaseGroupChatStore.KindName(message.Kind),
                ["text"] = condensed ? GroupTranscriptView.Condense(message.Text) : message.Text,
                ["time"] = message.CreatedUtc.ToString("O")
            });
        }

        return array;
    }

    private static JsonObject? AssignmentJson(GroupAssignmentInfo? assignment) =>
        assignment == null
            ? null
            : new JsonObject
            {
                ["id"] = assignment.Id,
                ["text"] = assignment.Text,
                ["status"] = ConfigDatabaseGroupChatStore.StatusName(assignment.Status),
                ["started"] = assignment.StartedUtc.ToString("O")
            };

    private static JsonObject Outcome(GroupAgentResult result) =>
        result.Ok
            ? ToolOk(new JsonObject { ["ok"] = true, ["seq"] = result.Message?.Seq })
            : ToolError(result.Reason ?? "Refused.");

    private static JsonObject ToolOk(JsonObject structured) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = structured.ToJsonString(Pretty) }),
        ["structuredContent"] = structured,
        ["isError"] = false
    };

    private static JsonObject ToolError(string message)
    {
        AutomatonDebug.Log($"[GROUPMCP] GroupMcpServer: tool error - {message}");
        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }),
            ["isError"] = true
        };
    }

    private static JsonObject Tool(string name, string description, JsonObject properties, params string[] required) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray(required.Select(item => (JsonNode)JsonValue.Create(item)!).ToArray())
        }
    };

    private static JsonObject Prop(string type, string description) => new() { ["type"] = type, ["description"] = description };

    private static string ModeName(GroupMemberMode mode) => mode == GroupMemberMode.Quiet ? "quiet" : "chat";

    private static string? Text(JsonObject arguments, string name)
    {
        var node = arguments[name];
        if (node is not JsonValue value)
        {
            return null;
        }

        return value.TryGetValue<string>(out var text) ? text : value.ToJsonString();
    }

    private static long? Long(JsonObject arguments, string name)
    {
        var node = arguments[name];
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<long>(out var number))
        {
            return number;
        }

        if (value.TryGetValue<double>(out var real))
        {
            return (long)real;
        }

        return value.TryGetValue<string>(out var text) && long.TryParse(text, out var parsed) ? parsed : null;
    }

    private static JsonObject Result(JsonNode id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };
}
