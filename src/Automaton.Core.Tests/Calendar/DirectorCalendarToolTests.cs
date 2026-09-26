using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Automaton.AI.Director;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests.Calendar;

/// <summary>
/// The Director runs the calendar through the workers' calendar_control, but never schedules
/// into its own conversation or a worker's, and defaults to the chat it is working in.
/// </summary>
public sealed class DirectorCalendarToolTests : IDisposable
{
    private readonly CalendarTestDatabase _db = new();
    private readonly SharedTools _shared = new();
    private DirectorConversationScope? _scope;

    public DirectorCalendarToolTests()
    {
        _shared.Add(new CalendarControlTool(_db.Calendar));
        var now = DateTime.UtcNow.ToString("O");
        _db.Database.Execute(@"INSERT INTO ConversationState(Id, State, SessionId, CreatedAt, UpdatedAt)
            VALUES('director/main', '{}', 'session-director', @Now, @Now)", new SqliteParameter("@Now", now));
    }

    public void Dispose() => _db.Dispose();

    private DirectorCalendarTool Tool(CalendarService? calendar = null) =>
        new(_shared, calendar ?? _db.Calendar, () => _scope);

    // A fresh context per call: Director tools refuse a repeat of the same call within one turn.
    private static Task<ToolResult> Run(ITool tool, string args) =>
        tool.ExecuteAsync(args, new ToolContext { SessionId = "session-director", Messages = new List<Message>() });

    private const string Create =
        "{\"operation\":\"create\",\"title\":\"Morning check\",\"description\":\"Check the build.\",\"dueDate\":\"2030-01-02\",\"dueTime\":\"09:00\"";

    [Fact]
    public async Task ItCreatesInTheNamedChat_ThroughTheWorkersTool()
    {
        var result = await Run(Tool(), Create + $",\"targetSessionId\":\"{CalendarTestDatabase.ThreadSessionId}\"}}");

        Assert.StartsWith("Scheduled: Morning check", result.Output);
        var task = Assert.Single(await _db.Calendar.ListAllAsync());
        Assert.Equal(CalendarTestDatabase.ThreadStateId, task.Schedule.TargetSessionId);
    }

    [Fact]
    public async Task WithNoTarget_ItUsesTheChatItIsWorkingIn()
    {
        _scope = new DirectorConversationScope("project:project-1:thread:thread-1", "thread-1", "project-1", "C:\\demo");

        var result = await Run(Tool(), Create + "}");

        Assert.StartsWith("Scheduled:", result.Output);
        Assert.Equal(CalendarTestDatabase.ThreadStateId, Assert.Single(await _db.Calendar.ListAllAsync()).Schedule.TargetSessionId);
    }

    [Fact]
    public async Task WithNoTarget_TheWorkspaceChatIsUsedWhenThatIsTheScope()
    {
        _scope = new DirectorConversationScope("workspace", null, null, "C:\\");

        await Run(Tool(), Create + "}");

        Assert.Equal(CalendarTestDatabase.WorkspaceStateId, Assert.Single(await _db.Calendar.ListAllAsync()).Schedule.TargetSessionId);
    }

    [Fact]
    public async Task WithNoTargetAndNoChat_ItAsksWhichChat_AndNeverUsesItsOwnConversation()
    {
        var result = await Run(Tool(), Create + "}");

        Assert.Contains("say which chat", result.Output);
        Assert.Empty(await _db.Calendar.ListAllAsync());
    }

    [Theory]
    [InlineData("director/main")]
    [InlineData("session-director")]
    public async Task ItRefusesItsOwnConversation_ByStateOrSessionId(string target)
    {
        var result = await Run(Tool(), Create + $",\"targetSessionId\":\"{target}\"}}");

        Assert.Contains("cannot run in your own conversation", result.Output);
        Assert.Empty(await _db.Calendar.ListAllAsync());
    }

    [Fact]
    public async Task AnUnknownChat_IsReported()
    {
        var result = await Run(Tool(), Create + ",\"targetSessionId\":\"nope\"}");

        Assert.Contains("no chat has the id 'nope'", result.Output);
    }

    [Fact]
    public async Task EveryOtherOperation_PassesThrough()
    {
        await Run(Tool(), Create + $",\"targetSessionId\":\"{CalendarTestDatabase.ThreadStateId}\"}}");
        var id = Assert.Single(await _db.Calendar.ListAllAsync()).Id;

        var threads = await Run(Tool(), "{\"operation\":\"threads\"}");
        var paused = await Run(Tool(), $"{{\"operation\":\"pause\",\"taskId\":\"{id}\"}}");
        var renamed = await Run(Tool(), $"{{\"operation\":\"update\",\"taskId\":\"{id}\",\"title\":\"Evening check\"}}");
        var listed = await Run(Tool(), "{\"operation\":\"list\"}");
        var deleted = await Run(Tool(), $"{{\"operation\":\"delete\",\"taskId\":\"{id}\"}}");

        Assert.Contains(CalendarTestDatabase.ThreadStateId, threads.Output);
        Assert.Contains("Paused", paused.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Evening check", renamed.Output);
        Assert.Contains("Evening check", listed.Output);
        Assert.Empty(await _db.Calendar.ListAllAsync());
        Assert.DoesNotContain("Error", deleted.Output);
    }

    [Fact]
    public async Task MovingATaskIntoItsOwnConversation_IsRefused()
    {
        await Run(Tool(), Create + $",\"targetSessionId\":\"{CalendarTestDatabase.ThreadStateId}\"}}");
        var id = Assert.Single(await _db.Calendar.ListAllAsync()).Id;

        var result = await Run(Tool(), $"{{\"operation\":\"update\",\"taskId\":\"{id}\",\"targetSessionId\":\"director/main\"}}");

        Assert.Contains("cannot run in your own conversation", result.Output);
        Assert.Equal(CalendarTestDatabase.ThreadStateId, (await _db.Calendar.GetTaskAsync(id))!.Schedule.TargetSessionId);
    }

    [Fact]
    public void ItsSchemaIsTheWorkersSchema()
    {
        var shared = _shared.Tools.Single().Parameters;

        Assert.Same(shared, Tool().Parameters);
    }

    [Fact]
    public async Task WithoutTheWorkersTool_ItSaysTheCalendarIsUnavailable()
    {
        var tool = new DirectorCalendarTool(new SharedTools(), _db.Calendar, () => null);

        var result = await Run(tool, "{\"operation\":\"list\"}");

        Assert.Contains("calendar is not available", result.Output);
        Assert.Equal("operation", Assert.Single(tool.Parameters.Required!));
    }

    [Fact]
    public void TheNowLine_GivesTheDateTimeAndZone()
    {
        var now = new DateTimeOffset(2026, 9, 26, 9, 5, 0, TimeSpan.FromHours(1));

        var message = DirectorConversationService.WithNow("Remind me tomorrow at nine.", now, TimeZoneInfo.Utc);

        Assert.Equal("[Now: Saturday 26 September 2026, 09:05 (UTC, UTC+01:00)]\nRemind me tomorrow at nine.", message);
    }

    private sealed class SharedTools : IToolRegistry
    {
        public List<ITool> Tools { get; } = new();

        public void Add(ITool tool) => Tools.Add(tool);

        public Task RegisterAsync(ITool tool)
        {
            Tools.Add(tool);
            return Task.CompletedTask;
        }

        public Task<bool> UnregisterAsync(string toolId) => Task.FromResult(Tools.RemoveAll(tool => tool.Id == toolId) > 0);

        public Task<ITool?> GetToolAsync(string toolId) => Task.FromResult(Tools.FirstOrDefault(tool => tool.Id == toolId));

        public Task<List<string>> GetToolIdsAsync() => Task.FromResult(Tools.Select(tool => tool.Id).ToList());

        public Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null) =>
            Task.FromResult(Tools.Select(tool => new ToolDefinition { Id = tool.Id, Description = tool.Description, Parameters = tool.Parameters }).ToList());
    }
}
