using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Search;
using SkiaSharp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed partial class ProfileProcessTests
{
    private readonly string _root = Path.Combine(CliTestEnvironment.HomeDirectory, "processes", Guid.NewGuid().ToString("N"));
    private string Profile => Path.Combine(_root, "profile");
    private string Workspace => Directory.CreateDirectory(Path.Combine(_root, "working folder")).FullName;

    [Fact]
    public void Home_selection_is_absolute_idempotent_and_frozen_after_first_use()
    {
        AutomatonPaths.ConfigureHomeDirectory(CliTestEnvironment.HomeDirectory + Path.DirectorySeparatorChar);
        Assert.Equal(CliTestEnvironment.HomeDirectory, AutomatonPaths.HomeDirectory);
        Assert.Throws<ArgumentException>(() => AutomatonPaths.ConfigureHomeDirectory("relative"));
        Assert.Throws<ArgumentException>(() => AutomatonPaths.ConfigureHomeDirectory(" "));
        Assert.Throws<InvalidOperationException>(() => AutomatonPaths.ConfigureHomeDirectory(Profile));
        Assert.Equal(CliTestEnvironment.HomeDirectory, AutomatonPaths.HomeDirectory);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("--version")]
    [InlineData("completion", "bash")]
    [InlineData("goal", "--help")]
    [InlineData("calendar", "--help")]
    [InlineData("inbox", "--help")]
    [InlineData("search", "--help")]
    [InlineData("chat", "history", "--help")]
    [InlineData("mcp", "--help")]
    [InlineData("browser", "--help")]
    [InlineData("doctor", "--help")]
    [InlineData("tools", "--help")]
    [InlineData("tools", "list", "--help")]
    [InlineData("review", "--help")]
    [InlineData("profile", "--help")]
    [InlineData("config", "--help")]
    public async Task Early_commands_ignore_even_an_invalid_profile(params string[] args)
    {
        using var process = Start("relative profile", args);
        var result = await process.Complete();
        Assert.Equal(0, result.Exit);
        Assert.NotEmpty(result.Output);
        Assert.Empty(result.Error);
        Assert.False(Directory.Exists(Path.Combine(_root, "relative profile")));
    }

    [Fact]
    public async Task Invalid_profile_returns_a_structured_error_before_creating_data()
    {
        using var process = Start("relative profile", "project", "list", "--format", "json");
        var result = await process.Complete();
        Assert.Equal(2, result.Exit);
        var json = Json(result.Output);
        Assert.Equal(2, json.GetProperty("exitCode").GetInt32());
        Assert.Contains("absolute", json.GetProperty("error").GetString());
        Assert.Empty(result.Error);
        Assert.False(Directory.Exists(Profile));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Review_executable_uses_local_Git_without_loading_even_an_invalid_profile(bool incomplete)
    {
        var folder = Workspace; ChangeReviewTests.Execute(folder, "git", "init", "--quiet"); await File.WriteAllTextAsync(Path.Combine(folder, "file.txt"), "before\n");
        ChangeReviewTests.Execute(folder, "git", "add", "--all"); ChangeReviewTests.Execute(folder, "git", "-c", "user.name=CLI fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "fixture");
        await File.WriteAllTextAsync(Path.Combine(folder, "file.txt"), "after\n");
        if (incomplete) await File.WriteAllBytesAsync(Path.Combine(folder, "binary"), [65, 0, 66]);
        using var process = Start("relative profile", "review", "--cwd", folder, "--format", "json"); var result = await process.Complete();
        Assert.Equal(incomplete ? 6 : 0, result.Exit); Assert.Empty(result.Error); var json = Json(result.Output);
        Assert.Equal("review", json.GetProperty("command").GetString()); Assert.Equal(!incomplete, json.GetProperty("data").GetProperty("complete").GetBoolean());
        Assert.Contains(json.GetProperty("data").GetProperty("files").EnumerateArray(), file => file.GetProperty("details").GetString()!.Contains("+after")); Assert.False(Directory.Exists(Profile)); Assert.False(Directory.Exists(Path.Combine(_root, "relative profile")));
        Assert.Equal("after\n", await File.ReadAllTextAsync(Path.Combine(folder, "file.txt")));
    }

    [Fact]
    public async Task Review_executable_returns_structured_unavailable_for_a_non_repository_without_creating_profile_data()
    {
        var result = await Run("review", "--cwd", Workspace, "--format", "json");
        Assert.Equal(5, result.Exit); Assert.Empty(result.Error); Assert.Contains("unavailable", Json(result.Output).GetProperty("error").GetString()); Assert.False(Directory.Exists(Profile));
    }

    [Theory]
    [InlineData("doctor", "not-run")]
    [InlineData("test", "passed-and-closed")]
    [Trait("Category", "BrowserAcceptance")]
    public async Task Browser_commands_work_without_a_provider_and_leave_no_private_profiles(string action, string expected)
    {
        var result = await Run("browser", action, "--format", "json");
        Assert.Equal(0, result.Exit); Assert.Empty(result.Error);
        var data = Json(result.Output).GetProperty("data");
        Assert.True(data.GetProperty("available").GetBoolean()); Assert.False(data.GetProperty("sandboxDisabled").GetBoolean());
        Assert.Equal(expected, data.GetProperty("test").GetString());
        Assert.False(File.Exists(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName)));
        var profiles = Path.Combine(Profile, "browser-profiles");
        if (Directory.Exists(profiles)) Assert.Empty(Directory.GetDirectories(profiles));
    }

    [Fact]
    public async Task Browser_diagnostics_report_a_missing_explicit_executable_without_downloading_or_creating_a_profile()
    {
        using var process = Start(Profile, Path.Combine(_root, "missing-browser.exe"), ["browser", "doctor", "--format", "json"]);
        var result = await process.Complete(); Assert.Equal(1, result.Exit); Assert.Empty(result.Error);
        Assert.Contains("existing absolute", Json(result.Output).GetProperty("error").GetString());
        Assert.False(Directory.Exists(Path.Combine(Profile, "browser-profiles")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shell_batch_timeout_reaps_descendants_and_background_requests_remain_unavailable(bool background)
    {
        if (!OperatingSystem.IsWindows()) return; // Unix descendant ownership still needs a platform implementation/acceptance.
        var command = $"dotnet \"{McpFixtures.AssemblyPath}\" process tree \"{Path.Combine(Workspace, "fixture.log")}\"";
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(ToolReply("shell", new { command, description = "Owned process fixture", background, timeout = 10000 })));
        Seed(provider.Url);
        var run = await Run("run", "Exercise CLI shell ownership", "--allow-tool", "shell", "--timeout", "2", "--cwd", Workspace, "--format", "json");
        Assert.Equal(background ? 5 : 124, run.Exit);
        Assert.Contains(background ? "unavailable" : "timeout", run.Output);
        if (background) Assert.False(File.Exists(Path.Combine(Workspace, "fixture.log")));
        else McpFixtures.AssertExited(Workspace);
        Assert.Equal(0, (await Run("project", "list", "--format", "json")).Exit);
    }

    [Fact]
    public async Task Killing_only_the_CLI_process_drops_its_private_job_and_reaps_native_descendants()
    {
        if (!OperatingSystem.IsWindows()) return;
        var record = Path.Combine(Workspace, "fixture.log");
        var command = $"dotnet \"{McpFixtures.AssemblyPath}\" process tree \"{record}\"";
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(ToolReply("shell", new { command, description = "Hard-kill fixture", timeout = 60000 })));
        Seed(provider.Url);
        using var process = Start(Profile, "run", "Exercise hard-kill ownership", "--allow-tool", "shell", "--timeout", "60", "--cwd", Workspace, "--format", "json");
        var ready = false; var until = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < until)
        {
            try { if (File.Exists(record) && McpFixtures.Records(Workspace).Length >= 2) { ready = true; break; } } catch (IOException) { }
            await Task.Delay(10);
        }
        Assert.True(ready, "Controlled descendants did not start.");
        process.KillRootOnly(); var result = await process.Complete(); Assert.NotEqual(0, result.Exit);
        McpFixtures.AssertExited(Workspace);
        Assert.Equal(0, (await Run("project", "list", "--format", "json")).Exit);
    }

    [Fact]
    public async Task Batch_CSharp_worker_runtime_failure_is_not_replayed_and_is_visible_to_the_provider()
    {
        await using var provider = new FakeProvider((number, _, _) => Task.FromResult(number == 1
            ? ToolReply("csharp_script", new { script = "File.AppendAllText(\"once.txt\", \"once\"); File.WriteAllText(\"profile.txt\", ConfigDatabase.Instance.DatabasePath); throw new InvalidOperationException(\"expected CLI script failure\");", timeoutMs = 10000 })
            : TextReply("Script failure recorded")));
        Seed(provider.Url);
        var desktop = Path.Combine(Profile, "config.db"); await File.WriteAllTextAsync(desktop, "desktop sentinel");
        var result = await Run("run", "Execute once", "--allow-tool", "csharp_script", "--cwd", Workspace, "--format", "jsonl");
        Assert.Equal(0, result.Exit); Assert.Equal("once", await File.ReadAllTextAsync(Path.Combine(Workspace, "once.txt")));
        var ended = Assert.Single(Lines(result.Output), line => line.GetProperty("type").GetString() == "tool-end");
        Assert.False(ended.GetProperty("data").GetProperty("success").GetBoolean());
        Assert.Equal(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName), await File.ReadAllTextAsync(Path.Combine(Workspace, "profile.txt")));
        Assert.Equal("desktop sentinel", await File.ReadAllTextAsync(desktop));
        _ = await provider.NextRequest(); var second = await provider.NextRequest();
        var tool = second.GetProperty("messages").EnumerateArray().Single(message => message.GetProperty("role").GetString() == "tool");
        Assert.Contains("expected CLI script failure", tool.GetProperty("content").ToString()); Assert.Contains("false", tool.GetProperty("content").ToString());
        Assert.Equal(2, provider.Count);
    }

    [Fact]
    public async Task Batch_timeout_stops_a_non_cooperative_CSharp_worker_and_preserves_profile_ownership_until_cleanup()
    {
        var marker = Path.Combine(Workspace, "script.pid");
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(ToolReply("csharp_script", new { script = $"File.WriteAllText({JsonSerializer.Serialize(marker)}, Environment.ProcessId.ToString()); while(true) {{ }}", noTimeout = true })));
        Seed(provider.Url);
        var result = await Run("run", "Exercise script turn deadline", "--allow-tool", "csharp_script", "--timeout", "4", "--cwd", Workspace, "--format", "json");
        Assert.Equal(124, result.Exit); Assert.True(File.Exists(marker));
        var pid = int.Parse(await File.ReadAllTextAsync(marker));
        try { using var worker = Process.GetProcessById(pid); Assert.True(worker.HasExited); } catch (ArgumentException) { }
        Assert.Equal(0, (await Run("project", "list", "--format", "json")).Exit); Assert.Equal(1, provider.Count);
    }

    [Fact]
    public async Task Script_questions_in_batch_remain_input_required_and_stop_the_worker()
    {
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(ToolReply("csharp_script", new { script = "await Context.AskQuestionCallback!(new QuestionRequest { Question = \"Choose a result\" }); return 1;", timeoutMs = 10000 })));
        Seed(provider.Url);
        var result = await Run("run", "Exercise script question", "--allow-tool", "csharp_script", "--cwd", Workspace, "--format", "json");
        Assert.Equal(4, result.Exit); Assert.Contains("input-required", result.Output); Assert.Equal(1, provider.Count);
    }

    [Theory]
    [InlineData(1, 6, 1)]
    [InlineData(2, 0, 2)]
    public async Task Physical_HTTP_retries_share_the_batch_request_budget(int requests, int exit, int sends)
    {
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Recovered")), number => number == 1 ? 503 : 200); Seed(provider.Url);
        var result = await Run("run", "Exercise retry accounting", "--max-requests", requests.ToString(), "--format", "json");
        Assert.Equal(exit, result.Exit); Assert.Equal(sends, provider.Count);
        var usage = Json(result.Output).GetProperty("usage"); Assert.Equal(sends, usage.GetProperty("requests").GetInt32()); Assert.True(usage.GetProperty("unconfirmedTokens").GetInt64() > 0);
    }

    [Fact]
    public async Task Oversized_model_stream_line_exits_with_resource_limit_without_retry()
    {
        // An SSE comment never becomes generated output: the transport must bound
        // the line before ReadLineAsync can allocate and decode the whole event.
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(":" + new string('x', 32 * 1024 * 1024) + "\n"));
        Seed(provider.Url);
        var result = await Run("run", "Exercise model transport limit", "--format", "json");
        Assert.Equal(6, result.Exit); Assert.Equal(1, provider.Count);
        Assert.Contains("line byte limit", result.Output);
    }

    [Theory]
    [InlineData(2, 6)]
    [InlineData(4, 0)]
    public async Task Second_opinion_fan_out_shares_the_main_turn_request_budget(int requests, int exit)
    {
        await using var alternateOne = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Review one")));
        await using var alternateTwo = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Review two")));
        await using var main = new FakeProvider((number, _, _) => Task.FromResult(number == 1 ? ToolReply("get_second_opinion", new { query = "Review this answer" }) : TextReply("Reviews handled")));
        Seed(main.Url, new Dictionary<string, string> { ["one"] = alternateOne.Url, ["two"] = alternateTwo.Url });
        var result = await Run("run", "Exercise review budget", "--allow-tool", "get_second_opinion", "--max-requests", requests.ToString(), "--format", "json");
        Assert.Equal(exit, result.Exit); Assert.InRange(main.Count + alternateOne.Count + alternateTwo.Count, 1, requests);
        var usage = Json(result.Output).GetProperty("usage"); Assert.Equal(requests, usage.GetProperty("requests").GetInt32()); Assert.Equal(1, usage.GetProperty("toolCalls").GetInt32());
        if (exit == 0) { Assert.Equal(2, main.Count); Assert.Equal(1, alternateOne.Count); Assert.Equal(1, alternateTwo.Count); }
        else Assert.Equal(1, main.Count);
    }

    [Fact]
    public async Task Second_opinion_output_counts_toward_the_shared_generated_text_budget()
    {
        await using var alternate = new FakeProvider((_, _, _) => Task.FromResult(TextReply(new string('x', 250))));
        await using var main = new FakeProvider((number, _, _) => Task.FromResult(number == 1 ? ToolReply("get_second_opinion", new { query = "Review" }) : TextReply("Must not request")));
        Seed(main.Url, new Dictionary<string, string> { ["review"] = alternate.Url });
        var result = await Run("run", "Exercise nested output", "--allow-tool", "get_second_opinion", "--max-output-chars", "200", "--format", "json");
        Assert.Equal(6, result.Exit); Assert.Equal(1, main.Count); Assert.Equal(1, alternate.Count);
        Assert.True(Json(result.Output).GetProperty("usage").GetProperty("generatedCharacters").GetInt64() > 200);
    }

    [Fact]
    public async Task Token_budget_can_refuse_the_first_request_before_the_provider_is_contacted()
    {
        await using var provider = new FakeProvider((_, _, _) => throw new Exception("No request was authorized")); Seed(provider.Url);
        var result = await Run("run", "Exercise token preflight", "--max-total-tokens", "1", "--format", "json");
        Assert.Equal(6, result.Exit); Assert.Equal(0, provider.Count); Assert.Equal(0, Json(result.Output).GetProperty("usage").GetProperty("requests").GetInt32());
    }

    [Theory]
    [InlineData(123, 0)]
    [InlineData(100001, 6)]
    public async Task Usage_only_stream_frames_reconcile_token_accounting_and_enforce_the_total(int reported, int exit)
    {
        var usageFrame = "data: " + JsonSerializer.Serialize(new { choices = Array.Empty<object>(), usage = new { prompt_tokens = reported - 23, completion_tokens = 23, total_tokens = reported } }) + "\n\n";
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Accounted").Replace("data: [DONE]", usageFrame + "data: [DONE]")));
        Seed(provider.Url);
        var result = await Run("run", "Exercise usage-only stream accounting", "--max-total-tokens", "100000", "--format", "json");
        Assert.Equal(exit, result.Exit); Assert.Equal(1, provider.Count);
        var usage = Json(result.Output).GetProperty("usage");
        Assert.Equal(reported, usage.GetProperty("reportedTokens").GetInt64()); Assert.Equal(0, usage.GetProperty("estimatedTokens").GetInt64());
    }

    [Fact]
    public async Task CSharp_host_calls_share_the_batch_tool_budget_and_stop_the_worker_before_a_second_write()
    {
        var script = "File.WriteAllText(\"budget-script.pid\", Environment.ProcessId.ToString()); var tool = await GetService<IToolRegistry>()!.GetToolAsync(\"write\"); for(int i=0;i<2;i++) await tool!.ExecuteAsync(JsonSerializer.Serialize(new { filePath = Path.Combine(WorkingDirectory, i + \".txt\"), content = \"written\" }), Context); return 1;";
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(ToolReply("csharp_script", new { script, noTimeout = true }))); Seed(provider.Url);
        // Separate cold worker/compiler startup from the tool-budget assertions.
        // The CLI still has its own finite deadline, shorter than this process watchdog.
        using var child = Start(Profile, "run", "Exercise nested host tools", "--allow-tool", "csharp_script", "--allow-tool", "write", "--max-tool-calls", "2", "--timeout", "30", "--cwd", Workspace, "--format", "json");
        var result = await child.Complete(TimeSpan.FromSeconds(45));
        Assert.Equal(6, result.Exit); Assert.True(File.Exists(Path.Combine(Workspace, "0.txt"))); Assert.False(File.Exists(Path.Combine(Workspace, "1.txt"))); Assert.Equal(1, provider.Count);
        Assert.Equal(2, Json(result.Output).GetProperty("usage").GetProperty("toolCalls").GetInt32());
        var pid = int.Parse(await File.ReadAllTextAsync(Path.Combine(Workspace, "budget-script.pid"))); try { using var process = Process.GetProcessById(pid); Assert.True(process.HasExited); } catch (ArgumentException) { }
    }

    [Fact]
    public async Task An_unscoped_shared_provider_keeps_its_existing_HTTP_retry_behavior()
    {
        Assert.Null(ExecutionBudgetScope.Current);
        await using var server = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Legacy retry")), number => number == 1 ? 503 : 200);
        var provider = new Automaton.AI.Providers.LlamaCppHttpProvider(server.Url, null);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await provider.GenerateResponseAsync([new() { Role = "user", Content = "Legacy provider contract" }], [], "fixture", cancellationToken: stop.Token, textDeltaCallback: _ => { });
        Assert.Equal("Legacy retry", result.Text); Assert.Equal(2, server.Count); Assert.Null(ExecutionBudgetScope.Current);
    }

    [Theory]
    [InlineData("project", "list", "--format", "json")]
    [InlineData("run", "hello", "--format", "json")]
    [InlineData("goal", "list", "--project", "not-opened", "--format", "json")]
    [InlineData("calendar", "list", "--format", "json")]
    [InlineData("inbox", "list", "--format", "json")]
    [InlineData("search", "needle", "--format", "json")]
    [InlineData("chat", "history", "id", "--format", "json")]
    [InlineData("doctor", "--format", "json")]
    [InlineData("tools", "list", "--format", "json")]
    public async Task Another_writer_fails_fast_without_opening_the_database(params string[] args)
    {
        using (CliProfileSession.Acquire(Profile))
        {
            using var contender = Start(Profile, args);
            var result = await contender.Complete();
            Assert.Equal(75, result.Exit);
            Assert.Equal(75, Json(result.Output).GetProperty("exitCode").GetInt32());
            Assert.Contains("already in use", Json(result.Output).GetProperty("error").GetString());
            Assert.Empty(result.Error);
            Assert.False(File.Exists(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName)));
        }
        using var afterRelease = Start(Profile, "project", "list", "--format", "json");
        Assert.Equal(0, (await afterRelease.Complete()).Exit);
        Assert.True(File.Exists(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName)));
        Assert.True(File.Exists(Path.Combine(Profile, CliProfileSession.LockFileName)));
    }

    [Fact]
    public async Task Workspace_commands_run_in_a_disposable_profile_and_preserve_the_desktop_database()
    {
        Directory.CreateDirectory(Profile);
        var desktop = Path.Combine(Profile, "config.db");
        await File.WriteAllTextAsync(desktop, "desktop sentinel");
        var project = Json((await Run("project", "add", Workspace, "--name", "Process project", "--format", "json")).Output)
            .GetProperty("data").GetProperty("id").GetString()!;
        var created = await Run("chat", "create", "--project", project, "--name", "Process chat", "--format", "json");
        Assert.Equal(0, created.Exit);
        var chat = Json(created.Output).GetProperty("data");
        var id = chat.GetProperty("stateId").GetString()!;
        Assert.Equal("Process chat", chat.GetProperty("name").GetString());
        var exported = Json((await Run("chat", "export", id)).Output).GetProperty("data");
        Assert.Equal(Workspace, exported.GetProperty("state").GetProperty("directory").GetString());
        Assert.Equal(project, exported.GetProperty("state").GetProperty("projectId").GetString());
        var cloned = await Run("chat", "clone", id, "--name", "Process copy", "--format", "json");
        Assert.Equal(0, cloned.Exit);
        var clone = Json(cloned.Output).GetProperty("data");
        Assert.NotEqual(id, clone.GetProperty("stateId").GetString()); Assert.Equal("Process copy", clone.GetProperty("name").GetString());
        var cloneExport = Json((await Run("chat", "export", clone.GetProperty("stateId").GetString()!)).Output).GetProperty("data");
        Assert.Equal(Workspace, cloneExport.GetProperty("state").GetProperty("directory").GetString());
        Assert.Equal("Process chat", Json((await Run("chat", "show", id, "--format", "json")).Output).GetProperty("data").GetProperty("chat").GetProperty("name").GetString());
        Assert.Equal("desktop sentinel", await File.ReadAllTextAsync(desktop));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Workspace));
        Assert.False(File.Exists(Path.Combine(_root, "configcli.db")));
    }

    [Fact]
    public async Task Configured_assistant_instructions_reach_new_and_resumed_process_requests_without_duplication()
    {
        await using var server = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Instructions applied")));
        Seed(server.Url);
        void Store(string text)
        {
            using var database = new ConfigDatabase(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName));
            database.Execute("INSERT OR REPLACE INTO Settings (Key,Value,UpdatedAt) VALUES ('system_prompt_template',@text,@at)",
                new SqliteParameter("@text", text), new SqliteParameter("@at", DateTime.UtcNow.ToString("O")));
        }
        Store("First configured instructions for [OSVERSION]");
        var first = await Run("run", "first turn", "--cwd", Workspace, "--format", "json"); Assert.Equal(0, first.Exit);
        var id = Json(first.Output).GetProperty("runId").GetString()!;
        var request = await server.NextRequest();
        Assert.Contains(request.GetProperty("messages").EnumerateArray(), message => message.GetProperty("role").GetString() == "system" && message.GetProperty("content").GetString()!.Contains("First configured instructions for "));
        Store("Second configured instructions");
        var second = await Run("run", "second turn", "--resume", id, "--format", "json"); Assert.Equal(0, second.Exit);
        request = await server.NextRequest();
        var systems = request.GetProperty("messages").EnumerateArray().Where(message => message.GetProperty("role").GetString() == "system").Select(message => message.GetProperty("content").GetString()!).ToArray();
        Assert.Single(systems, text => text.Contains("Second configured instructions"));
        Assert.Equal(1, systems.Sum(text => text.Split("Second configured instructions").Length - 1));
        Assert.DoesNotContain(systems, text => text.Contains("First configured instructions for "));
        Assert.Contains(request.GetProperty("messages").EnumerateArray(), message => message.GetProperty("content").ValueKind == JsonValueKind.String && message.GetProperty("content").GetString() == "first turn");
    }

    [Theory]
    [InlineData("json")]
    [InlineData("jsonl")]
    public async Task Real_process_streams_http_and_resumes_exactly_one_saved_input(string format)
    {
        await using var server = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Hello café ✓")));
        Seed(server.Url);
        var first = await Run("run", "first prompt", "--cwd", Workspace, "--format", format, "--max-tokens", "47");
        Assert.Equal(0, first.Exit);
        var events = Lines(first.Output);
        var final = Assert.Single(events, item => item.GetProperty("type").GetString() == "result");
        Assert.Equal("Hello café ✓", final.GetProperty("answer").GetString());
        Assert.Equal("completed", final.GetProperty("status").GetString());
        if (format == "json") Assert.Single(events);
        else Assert.Contains(events, item => item.GetProperty("type").GetString() == "assistant-delta");
        var request = await server.NextRequest();
        Assert.True(request.GetProperty("stream").GetBoolean());
        Assert.Equal("test-model", request.GetProperty("model").GetString());
        Assert.Equal(47, request.GetProperty("max_tokens").GetInt32());
        var id = final.GetProperty("runId").GetString()!;
        var second = await Run("run", "second prompt", "--resume", id, "--format", "json");
        Assert.Equal(0, second.Exit);
        var resumed = await server.NextRequest();
        var users = resumed.GetProperty("messages").EnumerateArray().Where(item => item.GetProperty("role").GetString() == "user").ToArray();
        Assert.Equal(2, users.Length);
        Assert.Equal("first prompt", users[0].GetProperty("content").GetString());
        Assert.Equal("second prompt", users[1].GetProperty("content").GetString());
        var exported = Json((await Run("chat", "export", id)).Output).GetProperty("data");
        Assert.Equal(Workspace, exported.GetProperty("state").GetProperty("directory").GetString());
        Assert.Equal(2, server.Count);
        Assert.False(File.Exists(SearchDatabase.PathFor(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName))));
    }

    [Fact]
    public async Task Hidden_write_is_denied_in_the_real_process_before_a_file_is_created()
    {
        var target = Path.Combine(Workspace, "must-not-exist.txt");
        await using var server = new FakeProvider((_, _, _) => Task.FromResult(ToolReply("write", new { filePath = target, content = "unexpected" })));
        Seed(server.Url);
        var result = await Run("run", "attempt tool", "--cwd", Workspace, "--format", "json");
        Assert.Equal(3, result.Exit);
        Assert.Equal("permission-denied", Json(result.Output).GetProperty("status").GetString());
        Assert.False(File.Exists(target));
        Assert.Equal(1, server.Count);
    }

    [Fact]
    public async Task Process_question_returns_input_required_and_preserves_the_question()
    {
        await using var server = new FakeProvider((_, _, _) => Task.FromResult(ToolReply("question", new { question = "Which branch?" })));
        Seed(server.Url);
        var result = await Run("run", "ask", "--cwd", Workspace, "--format", "jsonl");
        Assert.Equal(4, result.Exit);
        var events = Lines(result.Output);
        Assert.Contains(events, item => item.GetProperty("type").GetString() == "input-required");
        var terminal = Assert.Single(events, item => item.GetProperty("type").GetString() == "result");
        var saved = Json((await Run("chat", "export", terminal.GetProperty("runId").GetString()!)).Output);
        Assert.Contains("Which branch?", saved.GetProperty("data").GetProperty("state").GetRawText());
        Assert.Equal(1, server.Count);
    }

    [Fact]
    public async Task Explicitly_allowed_write_finishes_once_before_the_request_budget_stops_the_process()
    {
        var target = Path.Combine(Workspace, "authorized.txt");
        await using var server = new FakeProvider((_, _, _) => Task.FromResult(ToolReply("write", new { filePath = target, content = "authorized content" })));
        Seed(server.Url);
        var result = await Run("run", "approved write", "--cwd", Workspace, "--format", "jsonl", "--allow-tool", "write", "--max-requests", "1");
        Assert.Equal(6, result.Exit);
        Assert.Equal("authorized content", await File.ReadAllTextAsync(target));
        var events = Lines(result.Output);
        Assert.Single(events, item => item.GetProperty("type").GetString() == "tool-start");
        Assert.Single(events, item => item.GetProperty("type").GetString() == "tool-end");
        Assert.Equal("budget-exhausted", Assert.Single(events, item => item.GetProperty("type").GetString() == "result").GetProperty("status").GetString());
        Assert.Equal(1, server.Count);
    }

    [Fact]
    public async Task Streamed_output_budget_produces_one_failure_result_and_a_saved_chat()
    {
        await using var server = new FakeProvider((_, _, _) => Task.FromResult(TextReply("longer than the permitted output")));
        Seed(server.Url);
        var result = await Run("run", "short answer", "--cwd", Workspace, "--format", "jsonl", "--max-output-chars", "4");
        Assert.Equal(6, result.Exit);
        var terminal = Assert.Single(Lines(result.Output), item => item.GetProperty("type").GetString() == "result");
        Assert.Equal("budget-exhausted", terminal.GetProperty("status").GetString());
        Assert.Equal(0, (await Run("chat", "export", terminal.GetProperty("runId").GetString()!)).Exit);
        Assert.Equal(1, server.Count);
    }

    [Fact]
    public async Task Process_timeout_cancels_a_stalled_http_request_and_releases_profile_ownership()
    {
        await using var server = new FakeProvider(async (_, _, token) => { await Task.Delay(Timeout.Infinite, token); return ""; });
        Seed(server.Url);
        var result = await Run("run", "wait", "--cwd", Workspace, "--format", "json", "--timeout", "1");
        Assert.Equal(124, result.Exit);
        Assert.Equal("timeout", Json(result.Output).GetProperty("status").GetString());
        Assert.Equal(1, server.Count);
        Assert.Equal(0, (await Run("chat", "list", "--format", "json")).Exit);
    }

    [Fact]
    public async Task Killing_the_owner_releases_the_lock_and_retains_a_recoverable_journal_without_replay()
    {
        await using var server = new FakeProvider(async (_, _, token) => { await Task.Delay(Timeout.Infinite, token); return ""; });
        Seed(server.Url);
        using var owner = Start(Profile, "run", "interrupted prompt", "--cwd", Workspace, "--format", "jsonl");
        await server.NextRequest();
        Assert.Equal(75, (await Run("chat", "list", "--format", "json")).Exit);
        using (var separate = Start(Path.Combine(_root, "other profile"), "project", "list", "--format", "json"))
            Assert.Equal(0, (await separate.Complete()).Exit);
        owner.Kill();
        await owner.Complete();
        var chats = Json((await Run("chat", "list", "--format", "json")).Output).GetProperty("data");
        var interrupted = Assert.Single(chats.EnumerateArray());
        var id = interrupted.GetProperty("stateId").GetString()!;
        var before = Json((await Run("chat", "export", id)).Output).GetProperty("data");
        Assert.Equal(JsonValueKind.Object, before.GetProperty("recovery").ValueKind);
        Assert.Equal(0, (await Run("chat", "recover", id, "--format", "json")).Exit);
        var after = Json((await Run("chat", "export", id)).Output).GetProperty("data");
        Assert.Equal(JsonValueKind.Null, after.GetProperty("recovery").ValueKind);
        Assert.Single(after.GetProperty("state").GetProperty("messages").EnumerateArray(), message =>
            message.GetProperty("role").GetString() == "user" && message.GetProperty("content").GetString() == "interrupted prompt");
        Assert.Equal(1, server.Count);
    }

    [Fact]
    public async Task Real_goal_commands_and_batch_model_tools_share_project_identity_and_model_authorship()
    {
        var goalId = "";
        await using var server = new FakeProvider((number, _, _) => Task.FromResult(number == 1
            ? ToolReply("goal_task", new { goalId, task = "T1", status = "done", evidence = "Verified in the process test" })
            : TextReply("Task recorded")));
        Seed(server.Url);
        var project = Json((await Run("project", "add", Workspace, "--format", "json")).Output).GetProperty("data").GetProperty("id").GetString()!;
        var created = await Run("goal", "create", "Production goal", "--project", project, "--cwd", Workspace, "--format", "json");
        Assert.Equal(0, created.Exit);
        goalId = Json(created.Output).GetProperty("data").GetProperty("id").GetString()!;
        Assert.Equal(0, (await Run("goal", "task-add", goalId, "Verify the workflow", "--project", project, "--format", "json")).Exit);
        var chat = Json((await Run("chat", "create", "--project", project, "--format", "json")).Output).GetProperty("data").GetProperty("stateId").GetString()!;
        Assert.Equal(0, (await Run("goal", "focus", goalId, "--chat", chat, "--project", project, "--format", "json")).Exit);
        var run = await Run("run", "Finish the current task", "--resume", chat, "--allow-tool", "goal_task", "--format", "json");
        Assert.Equal(0, run.Exit);
        Assert.Equal("Task recorded", Json(run.Output).GetProperty("answer").GetString());
        var request = await server.NextRequest();
        Assert.Contains(goalId, request.GetRawText());
        Assert.Contains(request.GetProperty("tools").EnumerateArray(), tool => tool.GetProperty("function").GetProperty("name").GetString() == "goal_task");
        var shown = Json((await Run("goal", "show", goalId, "--project", project, "--format", "json")).Output).GetProperty("data");
        Assert.Equal("Done", shown.GetProperty("goal").GetProperty("tasks")[0].GetProperty("status").GetString());
        Assert.Contains(shown.GetProperty("journal").EnumerateArray(), entry => entry.GetProperty("author").GetString() == "Model");
        Assert.Equal(2, server.Count);
    }

    [Fact]
    public async Task Batch_task_list_tool_keeps_its_saved_conversation_session_identity()
    {
        await using var server = new FakeProvider((number, _, _) => Task.FromResult(number == 1
            ? ToolReply("task_list", new { items = new[] { new { text = "Inspect the change", status = "completed" }, new { text = "Review the result", status = "in_progress" } } })
            : TextReply("List saved")));
        Seed(server.Url);
        var result = await Run("run", "Track these steps", "--cwd", Workspace, "--allow-tool", "task_list", "--format", "json");
        Assert.Equal(0, result.Exit);
        var stateId = Json(result.Output).GetProperty("runId").GetString()!;
        var exported = Json((await Run("chat", "export", stateId)).Output).GetProperty("data").GetProperty("state");
        using var database = new ConfigDatabase(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName));
        var tasks = new Automaton.Core.Services.TaskLists.ChatTaskListStore(database).Get(exported.GetProperty("sessionId").GetString());
        Assert.Equal(2, tasks.Count);
        Assert.Equal("in_progress", tasks[1].Status);
        Assert.Equal("Review the result", tasks[1].Text);
    }

    [Fact]
    public async Task Calendar_management_processes_save_edit_and_inspect_without_starting_a_scheduler()
    {
        await using var server = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Must not be requested"))); Seed(server.Url);
        var project = Json((await Run("project", "add", Workspace, "--format", "json")).Output).GetProperty("data").GetProperty("id").GetString()!;
        var chat = Json((await Run("chat", "create", "--project", project, "--format", "json")).Output).GetProperty("data").GetProperty("stateId").GetString()!;
        var definition = Path.Combine(_root, "schedule definition.json");
        await File.WriteAllTextAsync(definition, "{\"title\":\"Past task\",\"instructions\":\"Do not execute while managing\",\"kind\":\"once\",\"dueDate\":\"2001-01-01\",\"dueTime\":\"08:00\",\"timeZoneId\":\"UTC\"}");
        var preview = await Run("calendar", "preview", "--file", definition, "--chat", chat, "--format", "json"); Assert.Equal(0, preview.Exit);
        Assert.Empty(Json((await Run("calendar", "list", "--all", "--format", "json")).Output).GetProperty("data").EnumerateArray());
        var created = await Run("calendar", "create", "--file", definition, "--chat", chat, "--format", "json"); Assert.Equal(0, created.Exit);
        var id = Json(created.Output).GetProperty("data").GetProperty("id").GetString()!;
        await File.WriteAllTextAsync(definition, "{\"title\":\"Renamed past task\"}");
        Assert.Equal(0, (await Run("calendar", "edit", id, "--file", definition, "--format", "json")).Exit);
        var shown = Json((await Run("calendar", "show", id, "--format", "json")).Output).GetProperty("data");
        Assert.Equal("Renamed past task", shown.GetProperty("task").GetProperty("title").GetString());
        Assert.Equal("Pending", shown.GetProperty("task").GetProperty("status").GetString());
        Assert.Empty(shown.GetProperty("runs").EnumerateArray()); Assert.Equal(0, server.Count);
        Assert.Equal(chat, Json((await Run("calendar", "source", id, "--format", "json")).Output).GetProperty("data").GetProperty("stateId").GetString());
        Assert.Equal(0, (await Run("inbox", "list", "--format", "json")).Exit);
    }

    [Fact]
    public async Task Search_and_history_processes_use_the_CLI_index_and_never_start_a_model_or_touch_desktop_data()
    {
        await using var server = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Must not be requested"))); Seed(server.Url);
        var desktop = Path.Combine(Profile, "config.db"); await File.WriteAllTextAsync(desktop, "desktop sentinel");
        var project = Json((await Run("project", "add", Workspace, "--format", "json")).Output).GetProperty("data").GetProperty("id").GetString()!;
        var chat = Json((await Run("chat", "create", "--project", project, "--format", "json")).Output).GetProperty("data").GetProperty("stateId").GetString()!;
        using (var database = new ConfigDatabase(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName)))
        {
            database.RecordFullTranscript(chat, [new Dictionary<string, object?> { ["messageId"] = "actual-message", ["role"] = "assistant", ["content"] = "Needle α😀 history" }], ["Earlier chapter needle"]);
            database.Execute("UPDATE ConversationState SET Revision=Revision+1 WHERE Id=@id", new SqliteParameter("@id", chat));
        }
        var searched = await Run("search", "needle", "--project", project, "--format", "json"); Assert.Equal(0, searched.Exit);
        var data = Json(searched.Output).GetProperty("data"); Assert.Equal("current", data.GetProperty("freshness").GetString());
        Assert.Equal(2, data.GetProperty("hits").GetArrayLength()); Assert.EndsWith("configcli.search.db", data.GetProperty("indexPath").GetString());
        var read = await Run("chat", "history", chat, "--message", "actual-message", "--format", "json"); Assert.Equal(0, read.Exit);
        Assert.Equal("Needle α😀 history", Assert.Single(Json(read.Output).GetProperty("data").GetProperty("messages").EnumerateArray()).GetProperty("content").GetString());
        Assert.Equal(0, (await Run("chat", "archive", chat)).Exit);
        Assert.Empty(Json((await Run("search", "needle", "--format", "json")).Output).GetProperty("data").GetProperty("hits").EnumerateArray());
        Assert.Equal(2, Json((await Run("search", "needle", "--archive", "archived", "--format", "json")).Output).GetProperty("data").GetProperty("hits").GetArrayLength());
        Assert.Equal("desktop sentinel", await File.ReadAllTextAsync(desktop)); Assert.Equal(0, server.Count);
        Assert.False(File.Exists(Path.Combine(Profile, "search.db")));
    }

    [Theory]
    [InlineData("json")]
    [InlineData("jsonl")]
    public async Task Real_attachment_only_runs_send_native_images_and_text_and_resume_without_binary_in_results(string format)
    {
        await using var server = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Attached"))); Seed(server.Url);
        var notes = Path.Combine(Workspace, "notes with spaces.md"); await File.WriteAllTextAsync(notes, "α+😀 attachment text");
        var picture = Path.Combine(Workspace, "image with spaces.png"); using (var image = new SKBitmap(32, 16)) File.WriteAllBytes(picture, image.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        var run = await Run("run", "--cwd", Workspace, "--attach", "notes with spaces.md", "--attach", "image with spaces.png", "--format", format);
        Assert.Equal(0, run.Exit);
        var first = await server.NextRequest();
        var user = first.GetProperty("messages").EnumerateArray().Single(item => item.GetProperty("role").GetString() == "user");
        var parts = user.GetProperty("content").EnumerateArray().ToList();
        Assert.Contains("α+😀 attachment text", parts.Single(item => item.GetProperty("type").GetString() == "text").GetProperty("text").GetString());
        var dataUri = parts.Single(item => item.GetProperty("type").GetString() == "image_url").GetProperty("image_url").GetProperty("url").GetString()!;
        Assert.StartsWith("data:image/png;base64,", dataUri);
        var payload = dataUri[(dataUri.IndexOf(',') + 1)..];
        Assert.DoesNotContain(payload, run.Output);
        var result = Assert.Single(Lines(run.Output), item => item.GetProperty("type").GetString() == "result");
        var id = result.GetProperty("runId").GetString()!;
        var exported = await Run("chat", "export", id, "--format", "json"); Assert.Equal(0, exported.Exit);
        Assert.DoesNotContain(payload, exported.Output);
        Assert.Equal(0, (await Run("run", "Follow up", "--resume", id, "--format", "json")).Exit);
        var second = await server.NextRequest();
        var original = second.GetProperty("messages").EnumerateArray().First(item => item.GetProperty("role").GetString() == "user");
        Assert.Contains(original.GetProperty("content").EnumerateArray(), item => item.GetProperty("type").GetString() == "image_url" && item.GetProperty("image_url").GetProperty("url").GetString() == dataUri);
        Assert.Equal(2, server.Count);
    }

    [Fact]
    public async Task Mcp_configuration_and_listing_do_not_launch_a_server_and_explicit_test_reaps_it()
    {
        var config = McpFixtures.Stdio(Workspace); config.Environment["API_TOKEN"] = "private-environment-value";
        config.Headers["Authorization"] = "Bearer private-header-value";
        var definition = Path.Combine(Workspace, "mcp.json"); await File.WriteAllTextAsync(definition, JsonSerializer.Serialize(config));
        Assert.Equal(0, (await Run("mcp", "set", "--file", definition, "--format", "json")).Exit);
        var listed = await Run("mcp", "list", "--format", "json"); Assert.Equal(0, listed.Exit);
        Assert.DoesNotContain("private-environment-value", listed.Output); Assert.DoesNotContain("private-header-value", listed.Output);
        Assert.Contains("API_TOKEN", listed.Output); Assert.False(File.Exists(Path.Combine(Workspace, "fixture.log")));
        var status = await Run("mcp", "status", "--format", "json"); Assert.Equal(0, status.Exit); Assert.Contains("this-process", status.Output);
        Assert.False(File.Exists(Path.Combine(Workspace, "fixture.log")));
        var test = await Run("mcp", "test", "fixture", "--timeout", "6", "--format", "json");
        Assert.Equal(0, test.Exit); Assert.Contains("2026-07-28", test.Output); McpFixtures.AssertExited(Workspace);
        Assert.DoesNotContain(McpFixtures.Records(Workspace), item => item.GetProperty("method").GetString() == "tools/call");
    }

    [Fact]
    public async Task Mcp_batch_requires_invocation_opt_in_and_exact_tool_allowance_and_cleans_up_processes()
    {
        await using var provider = new FakeProvider((number, _, _) => Task.FromResult(number is 2 or 4 ? ToolReply("mcp_fixture_echo", new { text = "α+😀 MCP result" }) : TextReply("Done"))); Seed(provider.Url);
        var definition = Path.Combine(Workspace, "mcp.json"); await File.WriteAllTextAsync(definition, JsonSerializer.Serialize(McpFixtures.Stdio(Workspace)));
        Assert.Equal(0, (await Run("mcp", "set", "--file", definition)).Exit);
        Assert.Equal(0, (await Run("run", "No MCP", "--cwd", Workspace, "--format", "json")).Exit);
        var first = await provider.NextRequest(); Assert.DoesNotContain("mcp_fixture_echo", first.GetRawText());
        Assert.False(File.Exists(Path.Combine(Workspace, "fixture.log")));
        var allowed = await Run("run", "Use echo", "--cwd", Workspace, "--mcp", "fixture", "--allow-tool", "mcp_fixture_echo", "--format", "jsonl");
        Assert.Equal(0, allowed.Exit); McpFixtures.AssertExited(Workspace);
        Assert.Contains(Lines(allowed.Output), item => item.GetProperty("type").GetString() == "mcp-status");
        var toolRequest = await provider.NextRequest(); Assert.Contains("mcp_fixture_echo", toolRequest.GetRawText());
        var followup = await provider.NextRequest();
        var toolMessage = Assert.Single(followup.GetProperty("messages").EnumerateArray(), message => message.GetProperty("role").GetString() == "tool");
        Assert.Contains("α+😀 MCP result", toolMessage.GetProperty("content").GetString());
        var denied = await Run("run", "Do not allow tools", "--cwd", Workspace, "--mcp", "fixture", "--format", "json");
        Assert.Equal(3, denied.Exit); McpFixtures.AssertExited(Workspace);
        Assert.Single(McpFixtures.Records(Workspace), item => item.GetProperty("method").GetString() == "tools/call");
        Assert.Equal(0, (await Run("mcp", "disable", "fixture")).Exit);
        Assert.Equal(5, (await Run("run", "Disabled", "--cwd", Workspace, "--mcp", "fixture", "--format", "json")).Exit);
        Assert.Equal(4, provider.Count);
    }

    [Fact]
    public async Task MCP_tool_images_reach_native_provider_parts_and_resume_from_cache_without_binary_in_outputs()
    {
        await using var provider = new FakeProvider((number, _, _) => Task.FromResult(number == 1 ? ToolReply("mcp_fixture_echo", new { }) : TextReply("Image handled"))); Seed(provider.Url);
        var picture = Path.Combine(Workspace, "tool-image.png"); using (var image = new SKBitmap(12, 6)) File.WriteAllBytes(picture, image.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        var server = McpFixtures.Stdio(Workspace, "image"); server.Environment["MCP_FIXTURE_IMAGE"] = picture;
        var definition = Path.Combine(Workspace, "mcp.json"); await File.WriteAllTextAsync(definition, JsonSerializer.Serialize(server));
        Assert.Equal(0, (await Run("mcp", "set", "--file", definition)).Exit);
        var run = await Run("run", "Get the tool image", "--cwd", Workspace, "--mcp", "fixture", "--allow-tool", "mcp_fixture_echo", "--format", "jsonl");
        Assert.Equal(0, run.Exit); await provider.NextRequest(); var second = await provider.NextRequest();
        var dataUri = Assert.Single(second.GetProperty("messages").EnumerateArray().Where(message => message.GetProperty("role").GetString() == "user" && message.GetProperty("content").ValueKind == JsonValueKind.Array)
            .SelectMany(message => message.GetProperty("content").EnumerateArray()), part => part.GetProperty("type").GetString() == "image_url").GetProperty("image_url").GetProperty("url").GetString()!;
        var payload = dataUri[(dataUri.IndexOf(',') + 1)..]; Assert.Equal(Convert.ToBase64String(await File.ReadAllBytesAsync(picture)), payload);
        Assert.DoesNotContain(payload, run.Output);
        var id = Assert.Single(Lines(run.Output), item => item.GetProperty("type").GetString() == "result").GetProperty("runId").GetString()!;
        var export = await Run("chat", "export", id, "--format", "json"); Assert.Equal(0, export.Exit); Assert.DoesNotContain(payload, export.Output);
        Assert.Equal(0, (await Run("run", "Follow up", "--resume", id, "--format", "json")).Exit);
        var resumed = await provider.NextRequest();
        Assert.Contains(resumed.GetProperty("messages").EnumerateArray().Where(message => message.GetProperty("content").ValueKind == JsonValueKind.Array)
            .SelectMany(message => message.GetProperty("content").EnumerateArray()), part => part.GetProperty("type").GetString() == "image_url" && part.GetProperty("image_url").GetProperty("url").GetString() == dataUri);
        Assert.Equal(3, provider.Count); Assert.Single(McpFixtures.Records(Workspace), record => record.GetProperty("method").GetString() == "tools/call"); McpFixtures.AssertExited(Workspace);
    }

    [Fact]
    public async Task Mcp_batch_timeout_cancels_the_tool_without_replay_and_releases_the_profile_after_cleanup()
    {
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(ToolReply("mcp_fixture_echo", new { text = "Once" }))); Seed(provider.Url);
        var definition = Path.Combine(Workspace, "mcp.json"); var mcpServer = McpFixtures.Stdio(Workspace, "hang"); mcpServer.ToolTimeoutSeconds = 30;
        await File.WriteAllTextAsync(definition, JsonSerializer.Serialize(mcpServer));
        Assert.Equal(0, (await Run("mcp", "set", "--file", definition)).Exit);
        // Leave room for a cold stdio process to initialize before testing the
        // batch deadline. It must expire before the tool's own 30-second limit.
        using var child = Start(Profile, "run", "Run once", "--cwd", Workspace, "--mcp", "fixture", "--allow-tool", "mcp_fixture_echo", "--timeout", "10", "--format", "json");
        var run = await child.Complete(TimeSpan.FromSeconds(25));
        Assert.Equal(124, run.Exit); McpFixtures.AssertExited(Workspace);
        Assert.Single(McpFixtures.Records(Workspace), item => item.GetProperty("method").GetString() == "tools/call");
        Assert.Equal(1, provider.Count);
        Assert.Equal(0, (await Run("project", "list", "--format", "json")).Exit);
    }

    [Theory]
    [InlineData("doctor", 5)]
    [InlineData("tools", 0)]
    public async Task Diagnostics_on_an_empty_profile_work_without_creating_a_database_or_default_config(string command, int expected)
    {
        var result = await Run(command == "doctor" ? ["doctor", "--format", "json"] : ["tools", "list", "--format", "json"]);
        Assert.Equal(expected, result.Exit); Assert.Empty(result.Error); var data = Json(result.Output).GetProperty("data");
        if (command == "tools") Assert.Equal(CliToolCatalog.Builtins.Count, data.GetProperty("tools").GetArrayLength());
        else Assert.Contains(data.GetProperty("checks").EnumerateArray(), check => check.GetProperty("id").GetString() == "model" && check.GetProperty("state").GetString() == "unconfigured");
        Assert.False(File.Exists(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName)));
        Assert.False(File.Exists(Path.Combine(Profile, "config.db"))); Assert.False(Directory.Exists(Path.Combine(Profile, "browser-profiles")));
    }

    [Theory]
    [InlineData("doctor")]
    [InlineData("tools")]
    public async Task Diagnostics_redact_secret_bearing_values_and_do_not_contact_configured_services(string command)
    {
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Must not run"))); Seed(provider.Url);
        var marker = Path.Combine(Workspace, "mcp-must-not-run.txt");
        string before;
        using (var database = new ConfigDatabase(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName)))
        {
            var config = JsonSerializer.Deserialize<AppConfig>(database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'"))!;
            config.Providers["process-test"].ApiKey = "SECRET_PROVIDER_KEY";
            config.Providers["process-test"].BaseUrl = provider.Url + "?token=SECRET_QUERY";
            config.Providers["process-test"].RequestParameters["private"] = JsonSerializer.SerializeToElement("SECRET_PARAMETER");
            config.McpServers = [new() { Name = "fixture", Command = "dotnet", Arguments = "SECRET_ARGUMENT " + marker,
                Environment = new() { ["PRIVATE_TOKEN"] = "SECRET_ENVIRONMENT" }, Headers = new() { ["Authorization"] = "SECRET_HEADER" } }];
            before = JsonSerializer.Serialize(config);
            database.Execute("UPDATE Config SET Value=@value WHERE Key='app_config'", new SqliteParameter("@value", before));
        }
        var sentinel = Path.Combine(Profile, "config.db"); await File.WriteAllTextAsync(sentinel, "desktop sentinel");
        var result = await Run(command == "doctor" ? ["doctor", "--format", "json"] : ["tools", "list", "--format", "json"]);
        Assert.Equal(0, result.Exit); Assert.Empty(result.Error); Assert.Equal(0, provider.Count); Assert.False(File.Exists(marker));
        foreach (var secret in new[] { "SECRET_PROVIDER_KEY", "SECRET_QUERY", "SECRET_PARAMETER", "SECRET_ARGUMENT", "SECRET_ENVIRONMENT", "SECRET_HEADER" }) Assert.DoesNotContain(secret, result.Output + result.Error);
        Assert.Equal("desktop sentinel", await File.ReadAllTextAsync(sentinel));
        using var reopened = new ConfigDatabase(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName));
        Assert.Equal(before, reopened.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'"));
        Assert.Equal(0, reopened.ExecuteScalar<long>("SELECT COUNT(*) FROM Config WHERE Key='device_identity'"));
        Assert.False(Directory.Exists(Path.Combine(Profile, "browser-profiles")));
    }

    [Theory]
    [InlineData("{\"private\":\"SECRET_BROKEN_JSON")]
    [InlineData("null")]
    [InlineData("{\"Llm\":null,\"Providers\":null}")]
    public async Task Invalid_diagnostic_configuration_is_a_structured_error_without_disclosing_its_contents(string value)
    {
        Seed("http://127.0.0.1:1");
        using (var database = new ConfigDatabase(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName)))
            database.Execute("UPDATE Config SET Value=@value WHERE Key='app_config'", new SqliteParameter("@value", value));
        var result = await Run("doctor", "--format", "json"); Assert.Equal(2, result.Exit); Assert.Empty(result.Error);
        Assert.Equal(2, Json(result.Output).GetProperty("exitCode").GetInt32()); Assert.DoesNotContain("SECRET_BROKEN_JSON", result.Output);
    }

    [Fact]
    public async Task Tools_text_output_and_mode_metadata_are_consistent_with_batch_lifetime_guards()
    {
        var text = await Run("tools", "list", "--mode", "run"); Assert.Equal(0, text.Exit); Assert.Empty(text.Error);
        Assert.Contains("background_worker [unavailable]", text.Output); Assert.Contains("read [available]", text.Output); Assert.Contains("Requires --allow-tool", text.Output);
        var chat = await Run("tools", "list", "--mode", "chat", "--format", "json"); Assert.Equal(0, chat.Exit);
        var tools = Json(chat.Output).GetProperty("data").GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal("configuration-required", tools.Single(tool => tool.GetProperty("id").GetString() == "background_worker").GetProperty("state").GetString());
        Assert.All(tools, tool => Assert.False(tool.GetProperty("requiresAllowTool").GetBoolean()));
    }

    [Fact]
    public async Task Diagnostics_do_not_import_legacy_configuration_or_create_the_application_schema()
    {
        var legacy = Directory.CreateDirectory(Path.Combine(_root, ".automaton")).FullName;
        var value = "{\"DefaultProvider\":\"legacy\",\"Providers\":{\"legacy\":{\"Type\":\"mock\",\"DefaultModel\":\"offline\",\"ApiKey\":\"SECRET_LEGACY_KEY\"}}}";
        await File.WriteAllTextAsync(Path.Combine(legacy, "config.json"), value);
        var result = await Run("doctor", "--format", "json"); Assert.Equal(5, result.Exit); Assert.Empty(result.Error);
        Assert.DoesNotContain("SECRET_LEGACY_KEY", result.Output); Assert.Equal(value, await File.ReadAllTextAsync(Path.Combine(legacy, "config.json")));
        Assert.False(File.Exists(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName)));
    }

    [Theory]
    [InlineData("mock", "configured", 0)]
    [InlineData("type", "unsupported", 5)]
    [InlineData("url", "invalid", 5)]
    [InlineData("disabled", "unconfigured", 5)]
    [InlineData("limits", "unconfigured", 5)]
    public async Task Doctor_distinguishes_model_configuration_failures_without_echoing_private_values(string variant, string state, int exit)
    {
        Seed("http://127.0.0.1:1");
        using (var database = new ConfigDatabase(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName)))
        {
            var config = JsonSerializer.Deserialize<AppConfig>(database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'"))!;
            var provider = config.Providers["process-test"];
            if (variant == "mock") provider.Type = "mock";
            if (variant == "type") provider.Type = "SECRET_UNSUPPORTED_TYPE";
            if (variant == "url") provider.BaseUrl = "SECRET_INVALID_ENDPOINT";
            if (variant == "disabled") provider.Enabled = false;
            if (variant == "limits") provider.MaxContextTokens = 0;
            database.Execute("UPDATE Config SET Value=@value WHERE Key='app_config'", new SqliteParameter("@value", JsonSerializer.Serialize(config)));
        }
        var result = await Run("doctor", "--format", "json"); Assert.Equal(exit, result.Exit); Assert.Empty(result.Error);
        var check = Json(result.Output).GetProperty("data").GetProperty("checks").EnumerateArray().Single(check => check.GetProperty("id").GetString() == "model");
        Assert.Equal(state, check.GetProperty("state").GetString()); Assert.DoesNotContain("SECRET_", result.Output);
    }

    [Fact]
    public async Task Diagnostics_bounds_definition_output_and_refuses_ambiguous_MCP_names()
    {
        Seed("http://127.0.0.1:1");
        using (var database = new ConfigDatabase(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName)))
        {
            var config = JsonSerializer.Deserialize<AppConfig>(database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'"))!;
            config.McpServers = Enumerable.Range(0, 35).Select(index => new McpServerConfig { Name = "server-" + index, Command = "not-launched" }).ToList();
            config.McpServers[1].Name = "SERVER-0";
            database.Execute("UPDATE Config SET Value=@value WHERE Key='app_config'", new SqliteParameter("@value", JsonSerializer.Serialize(config)));
        }
        var result = await Run("tools", "list", "--format", "json"); Assert.Equal(0, result.Exit); Assert.Empty(result.Error);
        var data = Json(result.Output).GetProperty("data"); Assert.Equal(3, data.GetProperty("mcpDefinitionsOmitted").GetInt32());
        var servers = data.GetProperty("mcp").EnumerateArray().ToArray(); Assert.Equal(32, servers.Length);
        Assert.Equal(2, servers.Count(server => server.GetProperty("state").GetString() == "invalid"));
    }

    [Fact]
    public async Task Diagnostic_configuration_reads_have_an_explicit_byte_bound()
    {
        Seed("http://127.0.0.1:1");
        using (var database = new ConfigDatabase(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName)))
            database.Execute("UPDATE Config SET Value=@value WHERE Key='app_config'", new SqliteParameter("@value", "{\"padding\":\"" + new string('x', 4 * 1024 * 1024) + "\"}"));
        var result = await Run("doctor", "--format", "json"); Assert.Equal(2, result.Exit); Assert.Empty(result.Error);
        Assert.Contains("4 MiB", Json(result.Output).GetProperty("error").GetString()); Assert.True(result.Output.Length < 1000);
    }

    [Fact]
    public async Task Read_only_executable_reads_files_with_a_request_only_policy_and_explicit_result_metadata()
    {
        var path = Path.Combine(Workspace, "review.txt"); await File.WriteAllTextAsync(path, "Read-only fixture source");
        await using var provider = new FakeProvider((number, _, _) => Task.FromResult(number == 1
            ? ToolReply("read", new { filePath = "review.txt" }) : TextReply("Reviewed fixture")));
        Seed(provider.Url);
        var result = await Run("run", "Review the source", "--read-only", "--allow-tool", "read,glob", "--cwd", Workspace, "--format", "json");
        Assert.Equal(0, result.Exit); Assert.Empty(result.Error); Assert.True(Json(result.Output).GetProperty("readOnly").GetBoolean());
        Assert.Equal("Read-only fixture source", await File.ReadAllTextAsync(path)); Assert.Equal(2, provider.Count);
        var first = await provider.NextRequest();
        Assert.Contains(first.GetProperty("messages").EnumerateArray(), message => message.GetProperty("role").GetString() == "system" && message.GetProperty("content").ToString().Contains(CliReadOnlyPolicy.PromptMarker));
        var schemas = first.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("function")).ToArray();
        Assert.DoesNotContain(schemas, schema => schema.GetProperty("name").GetString() == "write");
        var read = schemas.Single(schema => schema.GetProperty("name").GetString() == "read");
        Assert.False(read.GetProperty("parameters").GetProperty("properties").TryGetProperty("deviceId", out _));
        using var database = new ConfigDatabase(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName));
        Assert.DoesNotContain(CliReadOnlyPolicy.PromptMarker, database.ExecuteScalar<string>("SELECT State FROM ConversationState LIMIT 1"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_only_executable_refuses_write_requests_and_conflicting_grants_without_workspace_effects(bool conflictingAllow)
    {
        var path = Path.Combine(Workspace, "must-not-write.txt");
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(ToolReply("write", new { filePath = path, content = "Forbidden" }))); Seed(provider.Url);
        var result = await Run("run", "Review only", "--read-only", "--allow-tool", conflictingAllow ? "write" : "read", "--cwd", Workspace, "--format", "json");
        Assert.Equal(conflictingAllow ? 2 : 3, result.Exit); Assert.Equal(conflictingAllow ? 0 : 1, provider.Count); Assert.False(File.Exists(path));
        if (!conflictingAllow) { Assert.Empty(result.Error); Assert.True(Json(result.Output).GetProperty("readOnly").GetBoolean()); }
        else Assert.Contains("Read-only", result.Error);
    }

    [Fact]
    public async Task Read_only_executable_refuses_binary_staging_before_calling_the_provider()
    {
        var path = Path.Combine(Workspace, "review.bin"); await File.WriteAllBytesAsync(path, [0, 1, 2, 3]);
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Must not run"))); Seed(provider.Url);
        var result = await Run("run", "Review only", "--read-only", "--allow-tool", "read", "--attach", path, "--cwd", Workspace, "--format", "json");
        Assert.Equal(3, result.Exit); Assert.True(Json(result.Output).GetProperty("readOnly").GetBoolean()); Assert.Equal(0, provider.Count);
        Assert.Equal(new[] { path }, Directory.GetFileSystemEntries(Workspace));
    }

    [Fact]
    public async Task Profile_snapshot_commands_restore_real_chats_and_settings_without_provider_execution()
    {
        await using var provider = new FakeProvider((_, _, _) => throw new Exception("Snapshot must not contact the provider")); Seed(provider.Url);
        var project = Json((await Run("project", "add", Workspace, "--name", "Backup project", "--format", "json")).Output).GetProperty("data").GetProperty("id").GetString()!;
        var created = await Run("chat", "create", "--project", project, "--name", "Backup chat", "--format", "json"); Assert.Equal(0, created.Exit);
        var chat = Json(created.Output).GetProperty("data").GetProperty("stateId").GetString()!;
        var backup = Path.Combine(_root, "snapshot"); var target = Path.Combine(_root, "restored profile");
        var result = await Run("profile", "backup", backup, "--format", "json"); Assert.Equal(0, result.Exit); Assert.Empty(result.Error); Assert.Equal(0, Json(result.Output).GetProperty("exitCode").GetInt32());
        using (var verify = Start("relative ignored profile", "profile", "verify", backup, "--format", "json")) Assert.Equal(0, (await verify.Complete()).Exit);
        using (var restore = Start("relative ignored profile", "profile", "restore", backup, "--to", target, "--format", "json")) Assert.Equal(0, (await restore.Complete()).Exit);
        using (var restored = Start(target, "chat", "show", chat, "--format", "json"))
        {
            var reopened = await restored.Complete(); Assert.Equal(0, reopened.Exit);
            var data = Json(reopened.Output).GetProperty("data"); Assert.Equal("Backup chat", data.GetProperty("chat").GetProperty("name").GetString()); Assert.Equal(Workspace, data.GetProperty("state").GetProperty("directory").GetString());
        }
        using var database = new ConfigDatabase(Path.Combine(target, CliDatabaseBootstrap.DatabaseFileName));
        Assert.Contains(provider.Url, database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'")); Assert.Equal(0, provider.Count);
    }

    [Fact]
    public async Task Profile_backup_executable_obeys_writer_lease_and_does_not_publish_on_failure()
    {
        Seed("http://127.0.0.1:1/unused"); var backup = Path.Combine(_root, "blocked snapshot");
        using (CliProfileSession.Acquire(Profile))
        {
            var denied = await Run("profile", "backup", backup, "--format", "json");
            Assert.Equal(75, denied.Exit); Assert.Empty(denied.Error); Assert.Equal(75, Json(denied.Output).GetProperty("exitCode").GetInt32()); Assert.False(Directory.Exists(backup));
        }
        Assert.Equal(0, (await Run("profile", "backup", backup, "--format", "json")).Exit);
        var repeated = await Run("profile", "backup", backup, "--format", "json"); Assert.Equal(2, repeated.Exit);
        var existing = await Run("profile", "restore", backup, "--to", Profile, "--format", "json"); Assert.Equal(2, existing.Exit);
    }

    [Fact]
    public async Task Profile_backup_snapshots_legacy_schema_without_migrating_source_and_restored_schema_can_initialize()
    {
        Directory.CreateDirectory(Profile); var path = Path.Combine(Profile, "configcli.db");
        using (var old = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            old.Open(); using var sql = old.CreateCommand(); sql.CommandText = "CREATE TABLE Config(Key TEXT PRIMARY KEY, Value TEXT NOT NULL, UpdatedAt TEXT); INSERT INTO Config VALUES('backup-fixture','retained','2026-01-01T00:00:00Z');"; sql.ExecuteNonQuery();
        }
        var before = await File.ReadAllBytesAsync(path); var backup = Path.Combine(_root, "legacy backup"); var target = Path.Combine(_root, "legacy restored");
        Assert.Equal(0, (await Run("profile", "backup", backup, "--format", "json")).Exit);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        Assert.Equal(0, (await Run("profile", "restore", backup, "--to", target, "--format", "json")).Exit);
        using (var migrated = Start(target, "project", "list", "--format", "json")) Assert.Equal(0, (await migrated.Complete()).Exit);
        using var database = new ConfigDatabase(Path.Combine(target, "configcli.db")); Assert.Equal("retained", database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='backup-fixture'"));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Profile_copy_failures_return_a_failure_result_preserve_source_and_allow_a_clean_retry(bool restore)
    {
        await using var provider = new FakeProvider((_, _, _) => throw new Exception("Profile operations must not contact a provider")); Seed(provider.Url);
        var attachment = Path.Combine(Profile, "attachments", "locked-image"); Directory.CreateDirectory(Path.GetDirectoryName(attachment)!);
        var bytes = new byte[131072]; new Random(19).NextBytes(bytes); await File.WriteAllBytesAsync(attachment, bytes);
        var backup = Path.Combine(_root, "failure snapshot"); var target = Path.Combine(_root, "failure restored");
        if (restore) Assert.Equal(0, (await Run("profile", "backup", backup, "--format", "json")).Exit);
        var input = restore ? Path.Combine(backup, "attachments", "locked-image") : attachment;
        var destination = restore ? target : backup;
        var arguments = restore ? new[] { "profile", "restore", backup, "--to", target, "--format", "json" }
            : new[] { "profile", "backup", backup, "--format", "json" };
        using var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db"));
        var original = database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'");
        using (var inaccessible = new FileStream(input, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var failed = await Run(arguments); Assert.Equal(1, failed.Exit); Assert.Empty(failed.Error);
            var result = Json(failed.Output); Assert.Equal(1, result.GetProperty("exitCode").GetInt32()); Assert.Equal(JsonValueKind.Null, result.GetProperty("data").ValueKind);
            Assert.False(Directory.Exists(destination)); Assert.Empty(Directory.GetDirectories(_root, ".automaton-cli-backup-*"));
        }
        Assert.Equal(original, database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'"));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(attachment)); using (CliProfileSession.Acquire(Profile)) { }
        Assert.Equal(0, (await Run(arguments)).Exit);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(destination, "attachments", "locked-image"))); Assert.Equal(0, provider.Count);
    }

    [Fact]
    public async Task Recovery_resolution_executable_reviews_forks_and_exports_exact_archived_evidence_without_model_calls()
    {
        await using var provider = new FakeProvider((_, _, _) => throw new Exception("Recovery must not request a model")); Seed(provider.Url);
        var project = Json((await Run("project", "add", Workspace, "--format", "json")).Output).GetProperty("data").GetProperty("id").GetString()!;
        var chat = Json((await Run("chat", "create", "--project", project, "--name", "Recovery process", "--format", "json")).Output).GetProperty("data").GetProperty("stateId").GetString()!;
        string snapshot, saved;
        using (var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db")))
        {
            saved = database.ExecuteScalar<string>("SELECT State FROM ConversationState WHERE Id=@id", new SqliteParameter("@id", chat));
            var state = JsonSerializer.Deserialize<ConversationState>(saved)!; state.Messages = [new() { Id = "interrupted", Role = "assistant", Content = "Recovered process branch" }]; snapshot = JsonSerializer.Serialize(state);
            database.Execute("CREATE TABLE IF NOT EXISTS CliConversationRecovery (StateId TEXT PRIMARY KEY, BaseRevision INTEGER NOT NULL, Snapshot TEXT NOT NULL, ActiveToolCallId TEXT, CapturedAt TEXT NOT NULL)");
            database.Execute("INSERT INTO CliConversationRecovery VALUES (@id,0,@snapshot,NULL,'fixture')", new("@id", chat), new("@snapshot", snapshot));
        }
        var reviewed = await Run("chat", "recovery", chat, "--format", "json"); Assert.Equal(0, reviewed.Exit);
        var token = Json(reviewed.Output).GetProperty("data").GetProperty("token").GetString()!;
        var resolved = await Run("chat", "recover", chat, "--resolution", "keep-both", "--review", token, "--yes", "--format", "json"); Assert.Equal(0, resolved.Exit);
        var result = Json(resolved.Output).GetProperty("data"); var archive = result.GetProperty("archiveId").GetString()!; var copy = result.GetProperty("recoveredChat").GetProperty("stateId").GetString()!;
        var exported = await Run("chat", "recovery-archive", chat, archive, "--format", "json"); Assert.Equal(0, exported.Exit);
        Assert.Equal(saved, Json(exported.Output).GetProperty("data").GetProperty("Canonical").GetString()); Assert.Equal(snapshot, Json(exported.Output).GetProperty("data").GetProperty("Snapshot").GetString());
        var history = await Run("chat", "recovery-history", chat, "--limit", "1", "--format", "json"); Assert.Equal(0, history.Exit); Assert.Single(Json(history.Output).GetProperty("data").GetProperty("items").EnumerateArray());
        Assert.Equal(0, (await Run("chat", "show", copy, "--format", "json")).Exit); Assert.Equal(0, provider.Count);
        Assert.Equal(2, (await Run("chat", "recover", chat, "--resolution", "keep-saved", "--review", token, "--format", "json")).Exit);
    }

    [Fact]
    public async Task Chat_import_executable_round_trips_exports_into_new_profile_without_model_calls()
    {
        await using var provider = new FakeProvider((_, _, _) => throw new Exception("Import must not request a model")); Seed(provider.Url);
        var project = Json((await Run("project", "add", Workspace, "--format", "json")).Output).GetProperty("data").GetProperty("id").GetString()!;
        var chat = Json((await Run("chat", "create", "--project", project, "--name", "Transfer process", "--format", "json")).Output).GetProperty("data").GetProperty("stateId").GetString()!;
        var exported = await Run("chat", "export", chat, "--format", "json"); Assert.Equal(0, exported.Exit);
        var file = Path.Combine(_root, "transfer.json"); await File.WriteAllTextAsync(file, exported.Output);
        var destination = Path.Combine(_root, "destination profile");
        using (var process = Start(destination, "chat", "import", file, "--standalone", "--yes", "--format", "json"))
        {
            var result = await process.Complete(); Assert.Equal(0, result.Exit);
            var imported = Json(result.Output).GetProperty("data").GetProperty("stateId").GetString()!; Assert.NotEqual(chat, imported);
            using var show = Start(destination, "chat", "export", imported, "--format", "json"); var shown = await show.Complete(); Assert.Equal(0, shown.Exit);
            Assert.False(Json(shown.Output).GetProperty("data").GetProperty("state").GetProperty("fullPermissionMode").GetBoolean());
        }
        var refused = await Run("chat", "import", file, "--standalone", "--format", "json"); Assert.Equal(2, refused.Exit);
        await File.WriteAllTextAsync(file, "invalid JSON");
        var corrupt = await Run("chat", "import", file, "--standalone", "--yes", "--format", "json"); Assert.Equal(2, corrupt.Exit);
        Assert.Equal(0, provider.Count);
    }

    [Fact]
    public async Task Config_executable_show_is_redacted_and_does_not_migrate_or_create_a_database()
    {
        var empty = Path.Combine(_root, "empty config profile");
        using (var process = Start(empty, "config", "show", "--format", "json"))
        {
            var result = await process.Complete(); Assert.Equal(0, result.Exit); Assert.False(Json(result.Output).GetProperty("data").GetProperty("configured").GetBoolean());
            Assert.False(File.Exists(Path.Combine(empty, "configcli.db")));
        }
        Directory.CreateDirectory(Profile);
        var path = Path.Combine(Profile, "configcli.db");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open(); using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE Config (Key TEXT PRIMARY KEY, Value TEXT); INSERT INTO Config VALUES ('app_config',@value); PRAGMA user_version=17;";
            command.Parameters.AddWithValue("@value", """{"theme":"Grape","llm":{"provider":"cloud","model":"model"},"providers":{"cloud":{"type":"openai-compatible","apiKey":"secret-key","baseUrl":"https://secret-user:secret-pass@example.invalid/?key=secret-query","requestParameters":{"authorization":"secret-param"}}},"future":{"password":"secret-future"},"mcpServers":[{"name":"server","environment":{"TOKEN":"secret-mcp"}}]}""");
            command.ExecuteNonQuery();
        }
        var before = await File.ReadAllBytesAsync(path);
        var shown = await Run("config", "show", "--format", "json"); Assert.Equal(0, shown.Exit); Assert.DoesNotContain("secret-", shown.Output + shown.Error);
        Assert.True(Json(shown.Output).GetProperty("data").GetProperty("providers")[0].GetProperty("apiKeyConfigured").GetBoolean());
        Assert.Equal(before, await File.ReadAllBytesAsync(path)); Assert.False(File.Exists(Path.Combine(Profile, "config.db")));
    }

    [Fact]
    public async Task Config_executable_imports_only_selected_providers_preserves_unknown_fields_and_requires_explicit_replacement()
    {
        await using var provider = new FakeProvider((_, _, _) => throw new Exception("Configuration must not request a model")); Seed(provider.Url);
        using var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db"));
        var original = database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'")!;
        var raw = System.Text.Json.Nodes.JsonNode.Parse(original)!; raw["future"] = new System.Text.Json.Nodes.JsonObject { ["keep"] = "retained" };
        database.Execute("UPDATE Config SET Value=@value WHERE Key='app_config'", new SqliteParameter("@value", raw.ToJsonString()));
        var file = Path.Combine(_root, "providers.json");
        await File.WriteAllTextAsync(file, """{"providers":{"cloud":{"type":"openai-compatible","apiKey":"secret-import","baseUrl":"https://example.invalid/?secret-query","futureMetadata":{"retain":true},"requestParameters":{"future":"secret-param"}},"unselected":{"type":"openai-compatible","apiKey":"secret-unselected"}},"theme":"Light","permissionOverride":"all","future":{"keep":"overwritten"}}""");
        var imported = await Run("config", "import-providers", "--file", file, "--provider", "cloud", "--format", "json");
        Assert.Equal(0, imported.Exit); Assert.DoesNotContain("secret-", imported.Output + imported.Error);
        var updated = System.Text.Json.Nodes.JsonNode.Parse(database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'")!)!;
        Assert.Equal("retained", updated["future"]!["keep"]!.GetValue<string>());
        Assert.True(updated["providers"]!["cloud"]!["futureMetadata"]!["retain"]!.GetValue<bool>());
        Assert.Null(updated["providers"]!["unselected"]); Assert.Equal(raw["theme"]!.ToJsonString(), updated["theme"]!.ToJsonString());
        Assert.Equal(raw["permissionOverride"]!.ToJsonString(), updated["permissionOverride"]!.ToJsonString());
        var committed = updated.ToJsonString();
        var refused = await Run("config", "import-providers", "--file", file, "--provider", "cloud", "--format", "json"); Assert.Equal(2, refused.Exit);
        Assert.Equal(committed, database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'"));
        Assert.Equal(0, (await Run("config", "import-providers", "--file", file, "--provider", "cloud", "--replace", "--yes", "--format", "json")).Exit);
        Assert.Equal(0, provider.Count);
    }

    [Fact]
    public async Task Config_executable_updates_scoped_defaults_and_assistant_instructions_without_provider_calls()
    {
        await using var provider = new FakeProvider((_, _, _) => throw new Exception("Configuration must not request a model")); Seed(provider.Url);
        foreach (var (key, value) in new[] { ("theme", "grape"), ("llm.provider", "process-test"), ("llm.model", "configured-model"), ("llm.temperature", "0.3"), ("llm.maxTokens", "null"), ("permissionOverride", "ask") })
        {
            var result = await Run("config", "set", key, value, "--format", "json"); Assert.Equal(0, result.Exit);
        }
        var file = Path.Combine(_root, "assistant.txt"); await File.WriteAllTextAsync(file, "Private instructions α😀 [PROJECTCONTEXT]");
        var prompt = await Run("config", "set", "systemPrompt", "--value-file", file, "--format", "json"); Assert.Equal(0, prompt.Exit); Assert.DoesNotContain("Private instructions", prompt.Output + prompt.Error);
        var shown = Json((await Run("config", "show", "--format", "json")).Output).GetProperty("data");
        Assert.Equal("Grape", shown.GetProperty("theme").GetString()); Assert.Equal("configured-model", shown.GetProperty("llm").GetProperty("model").GetString());
        Assert.Equal("process-test", shown.GetProperty("defaultProvider").GetString());
        Assert.Equal("configured-model", shown.GetProperty("resolvedDefault").GetProperty("model").GetString());
        Assert.Equal(JsonValueKind.Null, shown.GetProperty("llm").GetProperty("maxTokens").ValueKind); Assert.True(shown.GetProperty("systemPromptConfigured").GetBoolean());
        using var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db"));
        Assert.Equal("Private instructions α😀 [PROJECTCONTEXT]", database.ExecuteScalar<string>("SELECT Value FROM Settings WHERE Key='system_prompt_template'"));
        Assert.Equal(0, (await Run("config", "set", "systemPrompt", "", "--format", "json")).Exit);
        Assert.Null(database.ExecuteScalar<string>("SELECT Value FROM Settings WHERE Key='system_prompt_template'")); Assert.Equal(0, provider.Count);
    }

    [Theory]
    [InlineData("llm.temperature", "NaN")]
    [InlineData("llm.temperature", "1,2")]
    [InlineData("llm.maxTokens", "0")]
    [InlineData("llm.contextLimitTokens", "-1")]
    [InlineData("llm.provider", "missing")]
    [InlineData("theme", "not-a-theme")]
    [InlineData("permissionOverride", "unexpected")]
    public async Task Config_executable_invalid_edits_leave_saved_configuration_unchanged(string key, string value)
    {
        Seed("http://127.0.0.1:1/unused"); using var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db"));
        var before = database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'");
        var result = await Run("config", "set", key, value, "--format", "json"); Assert.Equal(2, result.Exit);
        Assert.Equal(before, database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'"));
    }

    [Fact]
    public async Task Config_executable_bootstraps_an_empty_profile_and_the_configured_model_completes_a_batch_turn()
    {
        await using var provider = new FakeProvider((_, request, _) =>
        {
            Assert.Equal("first-model", request.GetProperty("model").GetString()); return Task.FromResult(TextReply("Configured chat works"));
        });
        Directory.CreateDirectory(_root); var file = Path.Combine(_root, "first provider.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { providers = new { first = new { type = "openai-compatible", baseUrl = provider.Url, defaultModel = "provider-initial-model" } } }));
        Assert.Equal(0, (await Run("config", "import-providers", "--file", file, "--provider", "first", "--format", "json")).Exit);
        Assert.Equal(0, (await Run("config", "set", "llm.provider", "first", "--format", "json")).Exit);
        Assert.Equal(0, (await Run("config", "set", "llm.model", "first-model", "--format", "json")).Exit);
        Assert.Equal(0, provider.Count);
        var result = await Run("run", "Hello", "--cwd", Workspace, "--format", "json"); Assert.Equal(0, result.Exit); Assert.Contains("Configured chat works", result.Output);
        Assert.Equal(1, provider.Count); Assert.False(File.Exists(Path.Combine(Profile, "config.db")));
    }

    [Theory]
    [InlineData("invalid-json")]
    [InlineData("duplicate")]
    [InlineData("invalid-metadata")]
    [InlineData("missing-provider")]
    [InlineData("case-collision")]
    public async Task Config_executable_refuses_invalid_multi_provider_imports_atomically_without_echoing_secrets(string kind)
    {
        Seed("http://127.0.0.1:1/unused"); using var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db"));
        var before = database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'");
        var json = kind switch
        {
            "invalid-json" => """{"providers":{"a":{"apiKey":"secret-value""",
            "duplicate" => """{"providers":{"a":{"apiKey":"secret-value","ApiKey":"secret-other"}}}""",
            "invalid-metadata" => """{"providers":{"a":{"type":"openai-compatible","apiKey":"secret-value"},"b":{"maxOutputTokens":-1}}}""",
            "missing-provider" => """{"providers":{"a":{"type":"openai-compatible","apiKey":"secret-value"}}}""",
            _ => """{"providers":{"PROCESS-TEST":{"type":"openai-compatible","apiKey":"secret-value"},"b":{"type":"openai-compatible"}}}"""
        };
        var file = Path.Combine(_root, "invalid.json"); await File.WriteAllTextAsync(file, json);
        var args = new List<string> { "config", "import-providers", "--file", file, "--provider", kind == "case-collision" ? "PROCESS-TEST" : "a", "--provider", "b", "--format", "json" };
        if (kind == "case-collision") args.AddRange(["--replace", "--yes"]);
        var result = await Run(args.ToArray()); Assert.Equal(2, result.Exit); Assert.DoesNotContain("secret-", result.Output + result.Error);
        Assert.Equal(before, database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Config_executable_reads_an_API_key_from_child_environment_without_printing_it(bool missing)
    {
        Seed("http://127.0.0.1:1/unused"); var file = Path.Combine(_root, "env provider.json");
        await File.WriteAllTextAsync(file, """{"providers":{"cloud":{"type":"openai-compatible"}}}""");
        var name = "AUTOMATON_CONFIG_TEST_" + Guid.NewGuid().ToString("N");
        using var process = Start(Profile, null, ["config", "import-providers", "--file", file, "--provider", "cloud", "--api-key-env", name, "--format", "json"],
            missing ? null : new Dictionary<string, string> { [name] = "secret-environment-credential" });
        var result = await process.Complete(); Assert.Equal(missing ? 2 : 0, result.Exit); Assert.DoesNotContain("secret-environment", result.Output + result.Error);
        using var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db"));
        var raw = System.Text.Json.Nodes.JsonNode.Parse(database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'")!)!;
        if (missing) Assert.Null(raw["providers"]!["cloud"]);
        else Assert.Equal("secret-environment-credential", raw["providers"]!["cloud"]!["apiKey"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("oversized")]
    [InlineData("invalid-utf8")]
    [InlineData("oversized-prompt")]
    public async Task Config_executable_rejects_bounded_file_failures_without_changing_settings(string kind)
    {
        Seed("http://127.0.0.1:1/unused"); using var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db"));
        var before = database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'");
        var file = Path.Combine(_root, "input-file");
        await File.WriteAllBytesAsync(file, kind switch { "oversized" => new byte[CliConfigStore.MaximumBytes + 1], "invalid-utf8" => [0xff, 0xff], _ => Encoding.UTF8.GetBytes(new string('x', CliPromptTemplates.MaximumCharacters + 1)) });
        var args = kind == "oversized-prompt" ? new[] { "config", "set", "systemPrompt", "--value-file", file, "--format", "json" }
            : new[] { "config", "import-providers", "--file", file, "--provider", "cloud", "--format", "json" };
        var result = await Run(args); Assert.Equal(2, result.Exit);
        Assert.Equal(before, database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'"));
        Assert.Null(database.ExecuteScalar<string>("SELECT Value FROM Settings WHERE Key='system_prompt_template'"));
    }

    [Fact]
    public async Task Config_executable_respects_the_profile_writer_lease_and_reports_structured_exit_75()
    {
        Seed("http://127.0.0.1:1/unused"); using var lease = CliProfileSession.Acquire(Profile);
        var result = await Run("config", "set", "theme", "Grape", "--format", "json");
        Assert.Equal(75, result.Exit); Assert.Equal(75, Json(result.Output).GetProperty("exitCode").GetInt32()); Assert.Empty(result.Error);
    }

    [Fact]
    public async Task Config_executable_first_setting_uses_the_same_defaults_as_interactive_startup()
    {
        var result = await Run("config", "set", "theme", "Grape", "--format", "json"); Assert.Equal(0, result.Exit);
        using var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db"));
        var actual = JsonSerializer.Deserialize<AppConfig>(database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'")!)!;
        var expected = ConfigService.CreateDefaultConfig(); expected.Theme = "Grape";
        CliConfigurationEditTests.Equivalent(expected, actual);
    }

    private void Seed(string url, IReadOnlyDictionary<string, string>? alternateUrls = null)
    {
        using var database = new ConfigDatabase(Path.Combine(Profile, CliDatabaseBootstrap.DatabaseFileName));
        var config = new AppConfig
        {
            DefaultProvider = "process-test", Llm = new LlmConfig { Provider = "process-test", Model = "test-model", MaxTokens = 100 },
            Providers = new() { ["process-test"] = new ProviderConfig { Type = "openai-compatible", BaseUrl = url, DefaultModel = "test-model" } }
        };
        if (alternateUrls != null) foreach (var pair in alternateUrls) config.Providers[pair.Key] = new() { Enabled = true, Type = "openai-compatible", BaseUrl = pair.Value, DefaultModel = "review-model" };
        database.Execute("INSERT INTO Config (Key, Value, UpdatedAt) VALUES ('app_config', @json, @at)",
            new SqliteParameter("@json", JsonSerializer.Serialize(config)), new SqliteParameter("@at", DateTime.UtcNow.ToString("O")));
    }

    private async Task<ProcessResult> Run(params string[] args)
    {
        using var process = Start(Profile, args);
        return await process.Complete();
    }

    private Child Start(string home, params string[] args) => Start(home, null, args);
    private Child Start(string home, string? browser, string[] args, IReadOnlyDictionary<string, string>? environment = null)
    {
        Directory.CreateDirectory(_root);
        var packaged = Environment.GetEnvironmentVariable("AUTOMATON_CLI_ACCEPTANCE_EXECUTABLE");
        if (packaged != null && (!Path.IsPathFullyQualified(packaged) || !File.Exists(packaged))) throw new InvalidOperationException("Packaged acceptance executable must be an existing absolute apphost path.");
        var start = new ProcessStartInfo(packaged ?? "dotnet")
        {
            WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment[CliProfileSession.HomeEnvironmentVariable] = home;
        if (browser != null) start.Environment["AUTOMATON_CLI_BROWSER"] = browser;
        if (packaged == null) start.ArgumentList.Add(typeof(Automaton.Cli.Services.Application).Assembly.Location);
        else
        {
            start.Environment["DOTNET_ROOT"] = Path.Combine(_root, "missing-dotnet-root");
            start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        }
        if (environment != null) foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return new(start);
    }

    private static JsonElement Json(string value) { using var document = JsonDocument.Parse(value); return document.RootElement.Clone(); }
    private static JsonElement[] Lines(string value) => value.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Json).ToArray();
    private static string TextReply(string text) => "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text }, finish_reason = "stop" } } }) + "\n\ndata: [DONE]\n\n";
    private static string ToolReply(string tool, object arguments) => "data: " + JsonSerializer.Serialize(new
    {
        choices = new[] { new { delta = new { tool_calls = new[] { new { index = 0, id = "process-tool", type = "function", function = new { name = tool, arguments = JsonSerializer.Serialize(arguments) } } } }, finish_reason = "tool_calls" } }
    }) + "\n\ndata: [DONE]\n\n";

    private sealed record ProcessResult(int Exit, string Output, string Error);
    private sealed class Child : IDisposable
    {
        private readonly Process _process;
        private readonly Task<string> _output;
        private readonly Task<string> _error;
        internal Child(ProcessStartInfo start)
        {
            _process = Process.Start(start)!;
            _output = _process.StandardOutput.ReadToEndAsync();
            _error = _process.StandardError.ReadToEndAsync();
            _process.StandardInput.Close();
        }
        internal void Kill() { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        internal void KillRootOnly() { if (!_process.HasExited) _process.Kill(); }
        internal async Task<ProcessResult> Complete(TimeSpan? watchdog = null)
        {
            try { await _process.WaitForExitAsync().WaitAsync(watchdog ?? TimeSpan.FromSeconds(12)); }
            finally { if (!_process.HasExited) Kill(); }
            return new(_process.ExitCode, await _output, await _error);
        }
        public void Dispose() { Kill(); _process.Dispose(); }
    }

    /// <summary>Loopback-only SSE endpoint; exercises the real HTTP provider in a child process.</summary>
    private sealed class FakeProvider : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Channel<JsonElement> _requests = Channel.CreateUnbounded<JsonElement>();
        private readonly Task _serving;
        private int _count;
        internal int Count => Volatile.Read(ref _count);
        internal string Url { get; }
        internal FakeProvider(Func<int, JsonElement, CancellationToken, Task<string>> response, Func<int, int>? status = null)
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1";
            _serving = Serve(response, status);
        }
        internal async Task<JsonElement> NextRequest() => await _requests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        private async Task Serve(Func<int, JsonElement, CancellationToken, Task<string>> response, Func<int, int>? status)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    try
                    {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    using var stream = client.GetStream();
                    var header = new List<byte>();
                    var one = new byte[1];
                    while (header.Count < 65536)
                    {
                        await stream.ReadExactlyAsync(one, _stop.Token);
                        header.Add(one[0]);
                        if (header.Count >= 4 && header.TakeLast(4).SequenceEqual(new byte[] { 13, 10, 13, 10 })) break;
                    }
                    var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n");
                    Assert.StartsWith("POST /v1/chat/completions ", lines[0]);
                    var length = int.Parse(lines.Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Split(':')[1]);
                    Assert.InRange(length, 1, 2_000_000);
                    var body = new byte[length];
                    await stream.ReadExactlyAsync(body, _stop.Token);
                    var request = Json(Encoding.UTF8.GetString(body));
                    var number = Interlocked.Increment(ref _count);
                    await _requests.Writer.WriteAsync(request, _stop.Token);
                    var content = Encoding.UTF8.GetBytes(await response(number, request, _stop.Token));
                    var code = status?.Invoke(number) ?? 200;
                    var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} Fixture\r\nRetry-After: 0\r\nContent-Type: text/event-stream\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(headers, _stop.Token);
                    await stream.WriteAsync(content, _stop.Token);
                    }
                    catch (IOException) { /* A cancelled client may close before its response is written. */ }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            finally { _requests.Writer.TryComplete(); }
        }
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel(); _listener.Stop();
            try { await _serving; } finally { _stop.Dispose(); }
        }
    }
}
