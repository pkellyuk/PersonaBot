using System.Net;
using System.Text;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.WebUi;
using Automaton.Desktop.Services.WebUi;
using Automaton.UI.Surfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// The browser's search and calendar: what an unapproved browser gets, what an
/// approved one sees, and that the calendar answers from a real
/// <see cref="CalendarService"/> over an isolated config.db.
/// </summary>
public sealed class WebUiFeatureEndpointsTests : IAsyncLifetime
{
    private const string ThreadStateId = "state-thread-1";
    private const string WorkspaceStateId = "desktop_default";

    private IHost _host = null!;
    private WebUiSessionService _sessions = null!;
    private string _directory = null!;
    private ConfigDatabase _database = null!;
    private CalendarService _calendar = null!;
    private Func<ConversationSearchService?> _search = () => null;

    public async Task InitializeAsync()
    {
        _directory = Path.Combine(Path.GetTempPath(), "automaton-webui-feature-tests", Guid.NewGuid().ToString("N"));
        _database = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        _calendar = new CalendarService(_database);
        Seed();

        _sessions = new WebUiSessionService(new InMemoryStore());
        var hub = new WebUiHub(new NullBridge());

        var features = new WebUiFeatures
        {
            Calendar = _calendar,
            Scheduler = null,
            Search = () => _search(),
            Summaries = ids => new Dictionary<string, ConversationSummary>(StringComparer.Ordinal),
        };

        _host = new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .Configure(app =>
                {
                    app.UseWebSockets();
                    WebUiEndpoints.Map(app, _sessions, hub, features);
                }))
            .Build();

        await _host.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _database.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Pooled handles on Windows can outlive ClearAllPools briefly; the temp folder is harmless.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void Seed()
    {
        var now = DateTime.UtcNow.ToString("O");
        _database.Execute("INSERT INTO Projects(Id, Name, Path, CreatedAt, UpdatedAt) VALUES('project-1', 'Demo', 'C:\\demo', @Now, @Now)",
            new SqliteParameter("@Now", now));
        _database.Execute(@"INSERT INTO Threads(Id, ProjectId, Name, StateFilePath, CreatedAt, LastModifiedAt)
            VALUES('thread-1', 'project-1', 'Main thread', @State, @Now, @Now)",
            new SqliteParameter("@State", ThreadStateId), new SqliteParameter("@Now", now));
        _database.Execute(@"INSERT INTO ConversationState(Id, ProjectId, ThreadId, State, SessionId, CreatedAt, UpdatedAt)
            VALUES(@State, 'project-1', 'thread-1', '{}', 'session-thread-1', @Now, @Now)",
            new SqliteParameter("@State", ThreadStateId), new SqliteParameter("@Now", now));
        _database.Execute(@"INSERT INTO ConversationState(Id, State, SessionId, CreatedAt, UpdatedAt)
            VALUES(@State, '{}', 'session-workspace', @Now, @Now)",
            new SqliteParameter("@State", WorkspaceStateId), new SqliteParameter("@Now", now));
    }

    private HttpClient CreateClient() => _host.GetTestClient();

    private string Approve() => _sessions.Approve(_sessions.BeginPairing("10.0.0.5", "Firefox").Id)!;

    private static HttpRequestMessage Request(HttpMethod method, string path, string token, string? json = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Cookie", $"automaton_webui={token}");
        if (json != null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static string Draft(string conversationId, string title = "Morning check")
    {
        var tomorrow = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd");
        return JsonSerializer.Serialize(new
        {
            title,
            instructions = "Look at the build and say whether it passed.",
            kind = "once",
            conversationId,
            dueDate = tomorrow,
            dueTime = "09:00",
            timeZoneId = "UTC",
            notify = "changes",
            missed = "run_once",
            endMode = "never",
        });
    }

    // ── gating ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Search_IsRefused_WhenUnauthenticated()
    {
        using var client = CreateClient();

        var response = await client.GetAsync("/webui/search?q=hello");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Calendar_IsRefused_WhenUnauthenticated()
    {
        using var client = CreateClient();

        var response = await client.GetAsync("/webui/calendar");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ── search ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Search_SaysSoWhenThereIsNoIndex()
    {
        using var client = CreateClient();
        _search = () => null;

        using var payload = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/webui/search?q=hello", Approve())));

        Assert.False(payload.RootElement.GetProperty("available").GetBoolean());
        Assert.Empty(payload.RootElement.GetProperty("chats").EnumerateArray());
    }

    [Fact]
    public void Search_GroupsHitsUnderTheirChat_InTheOrderTheIndexRankedThem()
    {
        var hits = new List<ConversationMessageHit>
        {
            new() { ConversationId = "s-b", StateId = "st-b", Role = "assistant", MarkedSnippet = "the \u0001build\u0002 passed" },
            new() { ConversationId = "s-a", StateId = "st-a", Role = "user", MarkedSnippet = "\u0001build\u0002 it" },
            new() { ConversationId = "s-b", StateId = "st-b", Role = "user", MarkedSnippet = "another \u0001build\u0002" },
        };

        var chats = WebUiSearchEndpoints.Group(hits, ids => new Dictionary<string, ConversationSummary>
        {
            ["s-a"] = new() { SessionId = "s-a", StateId = "st-a", Title = "Alpha", ProjectName = "Demo" },
        });

        var json = JsonDocument.Parse(JsonSerializer.Serialize(chats)).RootElement;
        Assert.Equal(2, json.GetArrayLength());

        // s-b came first in the ranking, so it stays first; it had no summary, so
        // it is named as untitled and opened by the hit's own state id.
        var first = json[0];
        Assert.Equal("st-b", first.GetProperty("id").GetString());
        Assert.Equal("Untitled chat", first.GetProperty("title").GetString());
        Assert.Equal(2, first.GetProperty("matches").GetInt32());

        var second = json[1];
        Assert.Equal("Alpha", second.GetProperty("title").GetString());
        Assert.Equal("Demo", second.GetProperty("project").GetString());
        Assert.Equal(1, second.GetProperty("matches").GetInt32());

        // Snippets are runs, not markup: the marker characters never reach the page.
        var parts = first.GetProperty("snippets")[0].GetProperty("parts");
        Assert.Equal("the ", parts[0].GetProperty("t").GetString());
        Assert.False(parts[0].GetProperty("m").GetBoolean());
        Assert.Equal("build", parts[1].GetProperty("t").GetString());
        Assert.True(parts[1].GetProperty("m").GetBoolean());
        Assert.Equal(" passed", parts[2].GetProperty("t").GetString());
    }

    [Fact]
    public void SplitMarked_HandlesUnmarkedAndEmptyText()
    {
        Assert.Empty(WebUiSearchEndpoints.SplitMarked(null));
        Assert.Empty(WebUiSearchEndpoints.SplitMarked(string.Empty));

        var plain = JsonDocument.Parse(JsonSerializer.Serialize(WebUiSearchEndpoints.SplitMarked("nothing marked"))).RootElement;
        Assert.Equal(1, plain.GetArrayLength());
        Assert.Equal("nothing marked", plain[0].GetProperty("t").GetString());
        Assert.False(plain[0].GetProperty("m").GetBoolean());
    }

    // ── calendar ───────────────────────────────────────────────────────

    [Fact]
    public async Task Calendar_ListsTasksNamedByTheirChat()
    {
        using var client = CreateClient();
        var task = new CalendarTask
        {
            Title = "Nightly report",
            Description = "Write the report.",
            TaskType = CalendarTaskType.OneOff,
            DueDate = DateTime.Today.AddDays(1),
            DueTime = "09:00",
            SourceSessionId = ThreadStateId,
            Schedule = new CalendarScheduleOptions { TargetSessionId = ThreadStateId, TimeZoneId = "UTC" },
        };
        task.NextRunAt = CalendarSchedule.InitialNextRunUtc(task, DateTime.UtcNow);
        await _calendar.CreateTaskAsync(task);

        using var payload = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/webui/calendar", Approve())));

        var root = payload.RootElement;
        Assert.True(root.GetProperty("available").GetBoolean());
        Assert.Equal(1, root.GetProperty("active").GetInt32());
        Assert.False(root.GetProperty("schedulerRunning").GetBoolean());

        var item = Assert.Single(root.GetProperty("items").EnumerateArray());
        Assert.Equal(task.Id, item.GetProperty("id").GetString());
        Assert.Equal("Nightly report", item.GetProperty("title").GetString());
        Assert.Equal("Pending", item.GetProperty("status").GetString());
        Assert.Equal(ThreadStateId, item.GetProperty("conversationId").GetString());
        Assert.Equal("Demo / Main thread", item.GetProperty("conversationTitle").GetString());
        Assert.Equal("once", item.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Calendar_MetaOffersTheChatsTheDesktopEditorOffers()
    {
        using var client = CreateClient();

        using var payload = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/webui/calendar?action=meta", Approve())));

        var chats = payload.RootElement.GetProperty("chats").EnumerateArray().ToList();
        Assert.Contains(chats, c => c.GetProperty("id").GetString() == ThreadStateId && c.GetProperty("title").GetString() == "Demo / Main thread");
        Assert.Contains(chats, c => c.GetProperty("id").GetString() == WorkspaceStateId && c.GetProperty("title").GetString() == "Workspace chat");
        Assert.NotEmpty(payload.RootElement.GetProperty("timeZones").EnumerateArray());
    }

    [Fact]
    public async Task Calendar_CreatesATaskFromTheEditorsDraft()
    {
        using var client = CreateClient();
        var token = Approve();

        using var created = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Post, "/webui/calendar?action=create", token, Draft(ThreadStateId))));

        Assert.True(created.RootElement.GetProperty("ok").GetBoolean());
        var id = created.RootElement.GetProperty("item").GetProperty("id").GetString()!;

        var stored = await _calendar.GetTaskAsync(id);
        Assert.NotNull(stored);
        Assert.Equal("Morning check", stored!.Title);
        Assert.Equal(ThreadStateId, stored.Schedule.TargetSessionId);
        Assert.Equal(ThreadStateId, stored.SourceSessionId);
        Assert.NotNull(stored.NextRunAt);
    }

    [Fact]
    public async Task Calendar_RefusesACreateInAChatItDoesNotKnow()
    {
        using var client = CreateClient();

        using var payload = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Post, "/webui/calendar?action=create", Approve(), Draft("no-such-chat"))));

        Assert.False(payload.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("Choose a chat", payload.RootElement.GetProperty("error").GetString());
        Assert.Empty(await _calendar.ListAllAsync());
    }

    [Fact]
    public async Task Calendar_PausesResumesAndDeletes()
    {
        using var client = CreateClient();
        var token = Approve();

        using var created = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Post, "/webui/calendar?action=create", token, Draft(ThreadStateId))));
        var id = created.RootElement.GetProperty("item").GetProperty("id").GetString()!;

        using var paused = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Post, $"/webui/calendar?id={id}&action=pause", token)));
        Assert.True(paused.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("Paused", paused.RootElement.GetProperty("item").GetProperty("status").GetString());

        // Pausing what is already paused is refused with a reason, not silently.
        using var again = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Post, $"/webui/calendar?id={id}&action=pause", token)));
        Assert.False(again.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("pending", again.RootElement.GetProperty("error").GetString());

        using var resumed = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Post, $"/webui/calendar?id={id}&action=resume", token)));
        Assert.Equal("Pending", resumed.RootElement.GetProperty("item").GetProperty("status").GetString());

        using var deleted = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Post, $"/webui/calendar?id={id}&action=delete", token)));
        Assert.True(deleted.RootElement.GetProperty("ok").GetBoolean());
        Assert.Null(await _calendar.GetTaskAsync(id));
    }

    [Fact]
    public async Task Calendar_RunNowIsRefused_WithoutAScheduler()
    {
        using var client = CreateClient();
        var token = Approve();

        using var created = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Post, "/webui/calendar?action=create", token, Draft(ThreadStateId))));
        var id = created.RootElement.GetProperty("item").GetProperty("id").GetString()!;

        using var ran = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Post, $"/webui/calendar?id={id}&action=run_now", token)));

        Assert.False(ran.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("scheduler", ran.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Calendar_IsNotFound_ForATaskThatDoesNotExist()
    {
        using var client = CreateClient();

        var response = await client.SendAsync(Request(HttpMethod.Post, "/webui/calendar?id=nope&action=pause", Approve()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Calendar_MonthCountsAPendingTaskOnItsDay()
    {
        using var client = CreateClient();
        var token = Approve();

        using var created = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Post, "/webui/calendar?action=create", token, Draft(ThreadStateId))));
        var id = created.RootElement.GetProperty("item").GetProperty("id").GetString()!;

        var tomorrow = DateTime.Today.AddDays(1);
        var from = tomorrow.AddDays(-3).ToString("yyyy-MM-dd");
        var to = tomorrow.AddDays(3).ToString("yyyy-MM-dd");
        using var month = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Get, $"/webui/calendar?action=month&from={from}&to={to}", token)));

        var days = month.RootElement.GetProperty("days").EnumerateArray().ToList();
        var onTheDay = days.Single(d => d.GetProperty("date").GetString() == tomorrow.ToString("yyyy-MM-dd"));
        Assert.Equal(1, onTheDay.GetProperty("count").GetInt32());
        Assert.Equal(id, onTheDay.GetProperty("taskIds")[0].GetString());
        Assert.All(days.Where(d => d.GetProperty("date").GetString() != tomorrow.ToString("yyyy-MM-dd")),
            d => Assert.Equal(0, d.GetProperty("count").GetInt32()));
    }

    [Fact]
    public async Task Calendar_PreviewDescribesADraftWithoutSavingIt()
    {
        using var client = CreateClient();

        using var preview = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Post, "/webui/calendar?action=preview", Approve(), Draft(ThreadStateId))));

        Assert.True(preview.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(preview.RootElement.GetProperty("summary").GetString()));
        Assert.Empty(await _calendar.ListAllAsync());
    }

    [Fact]
    public async Task Calendar_HistoryListsRunsNewestFirst()
    {
        using var client = CreateClient();
        var token = Approve();

        using var created = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Post, "/webui/calendar?action=create", token, Draft(ThreadStateId))));
        var id = created.RootElement.GetProperty("item").GetProperty("id").GetString()!;

        await _calendar.SaveRunAsync(new CalendarRun { TaskId = id, StartedAt = DateTime.UtcNow.AddMinutes(-10), FinishedAt = DateTime.UtcNow.AddMinutes(-9), Outcome = "Succeeded", Summary = "older", SessionId = ThreadStateId });
        await _calendar.SaveRunAsync(new CalendarRun { TaskId = id, StartedAt = DateTime.UtcNow.AddMinutes(-1), FinishedAt = DateTime.UtcNow, Outcome = "Failed", Summary = "newer", SessionId = ThreadStateId });

        using var history = await ReadJsonAsync(await client.SendAsync(Request(HttpMethod.Get, $"/webui/calendar?id={id}&action=history", token)));

        var runs = history.RootElement.GetProperty("runs").EnumerateArray().ToList();
        Assert.Equal(2, runs.Count);
        Assert.Equal("newer", runs[0].GetProperty("summary").GetString());
        Assert.Equal("Failed", runs[0].GetProperty("outcome").GetString());
        Assert.Equal(ThreadStateId, runs[0].GetProperty("sessionId").GetString());
        Assert.Equal("older", runs[1].GetProperty("summary").GetString());
    }

    // ── plumbing ───────────────────────────────────────────────────────

    /// <summary>A bridge that does nothing: these tests never open the socket.</summary>
    private sealed class NullBridge : IWebUiChatBridge
    {
#pragma warning disable CS0067
        public event EventHandler? TranscriptChanged;
        public event EventHandler? TreeChanged;
        public event EventHandler? ModelsChanged;
        public event EventHandler? StatusChanged;
        public event EventHandler? AttachmentsChanged;
        public event EventHandler? EffortChanged;
        public event EventHandler? PermissionChanged;
        public event EventHandler? QuestionChanged;
#pragma warning restore CS0067

        public string BuildTranscriptJson() => """{"event":"TranscriptReset","messages":[]}""";
        public string BuildTreeJson() => """{"event":"TreeUpdate","nodes":[]}""";
        public string BuildStatusJson() => """{"event":"GenerationStatus","isBusy":false,"statusText":"Ready"}""";
        public string BuildModelsJson() => """{"event":"ModelsUpdate","canSelect":false,"models":[]}""";
        public string BuildEffortJson() => """{"event":"EffortUpdate","canChange":false}""";
        public string BuildPermissionJson() => """{"event":"PermissionRequest","show":false}""";
        public string BuildQuestionJson() => """{"event":"QuestionRequest","show":false}""";
        public string BuildAttachmentsJson() => """{"event":"AttachmentsUpdate","items":[]}""";
        public Task SelectModelAsync(string key) => Task.CompletedTask;
        public Task CycleEffortAsync() => Task.CompletedTask;
        public Task<WebUiSendResult> SendAsync(string text) => Task.FromResult(WebUiSendResult.Ok());
        public Task SelectNodeAsync(string key) => Task.CompletedTask;
        public Task OpenConversationAsync(string stateId) => Task.CompletedTask;
        public void Stop() { }
        public Task RespondToPermissionAsync(bool granted) => Task.CompletedTask;
        public Task AnswerQuestionAsync(IReadOnlyList<string> selectedOptions, string freeText) => Task.CompletedTask;
        public WebUiNodeActions DescribeNodeActions(string key) => default;
        public Task<WebUiActionResult> CreateChatAsync(string key) => Task.FromResult(WebUiActionResult.Success());
        public Task<WebUiActionResult> RenameChatAsync(string key, string newName) => Task.FromResult(WebUiActionResult.Success());
        public Task<WebUiActionResult> DeleteChatAsync(string key) => Task.FromResult(WebUiActionResult.Success());
        public Task<WebUiAttachResult> AttachAsync(string fileName, byte[] bytes) => Task.FromResult(WebUiAttachResult.Rejected("no"));
        public Task RemoveAttachmentAsync(string id) => Task.CompletedTask;
        public Task ClearAttachmentsAsync() => Task.CompletedTask;
        public Task<WebUiImage?> GetTranscriptImageAsync(string id) => Task.FromResult<WebUiImage?>(null);
        public WebUiClearTarget DescribeClearTarget() => default;
        public Task ClearChatAsync() => Task.CompletedTask;
    }

    private sealed class InMemoryStore : IWebUiSessionStore
    {
        private readonly Dictionary<string, WebUiSessionRecord> _rows = new(StringComparer.Ordinal);

        public void Insert(WebUiSessionRecord record) => _rows[record.TokenHash] = record;
        public WebUiSessionRecord? Find(string tokenHash) => _rows.GetValueOrDefault(tokenHash);
        public void Touch(string tokenHash, DateTimeOffset seenAt) { }
        public void Delete(string tokenHash) => _rows.Remove(tokenHash);
        public IReadOnlyList<WebUiSessionRecord> List() => _rows.Values.ToList();
        public int DeleteAll() { var n = _rows.Count; _rows.Clear(); return n; }
    }
}
