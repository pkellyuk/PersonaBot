using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed partial class ProfileProcessTests
{
    [Fact]
    public async Task Models_executable_cold_listing_and_test_do_not_create_a_database()
    {
        var listed = await Run("models", "list", "--format", "json");
        Assert.Equal(0, listed.Exit); Assert.False(Json(listed.Output).GetProperty("data").GetProperty("configured").GetBoolean());
        Assert.Empty(Json(listed.Output).GetProperty("data").GetProperty("providers").EnumerateArray());
        var tested = await Run("models", "test", "--format", "json"); Assert.Equal(2, tested.Exit);
        Assert.False(File.Exists(Path.Combine(Profile, "configcli.db"))); Assert.False(File.Exists(Path.Combine(Profile, "config.db")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Models_executable_sets_the_actual_default_atomically_and_preserves_unknown_settings(bool legacyMissingLlm)
    {
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(TextReply("Actual model selected"))); Seed(provider.Url);
        using var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db"));
        var raw = JsonNode.Parse(database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'")!)!.AsObject();
        raw["futureSettings"] = new JsonObject { ["credential"] = "synthetic-secret" };
        raw["providers"]!["other"] = new JsonObject { ["type"] = "openai-compatible", ["baseUrl"] = provider.Url, ["apiKey"] = "synthetic-secret", ["defaultModel"] = "original-other", ["futureProvider"] = 42 };
        if (legacyMissingLlm) raw.Remove("llm");
        SaveModelsRaw(database, raw);
        var listed = await Run("models", "list", "--format", "json"); Assert.Equal(0, listed.Exit); Assert.Equal(0, provider.Count);
        Assert.DoesNotContain("synthetic-secret", listed.Output + listed.Error); Assert.DoesNotContain(provider.Url, listed.Output);
        var changed = await Run("models", "set", "--provider", "other", "--model", "replacement", "--format", "json"); Assert.Equal(0, changed.Exit);
        var stored = JsonNode.Parse(database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'")!)!;
        Assert.Equal("other", stored["defaultProvider"]!.GetValue<string>()); Assert.Equal("other", stored["llm"]!["provider"]!.GetValue<string>());
        Assert.Equal("replacement", stored["providers"]!["other"]!["defaultModel"]!.GetValue<string>());
        Assert.Equal("replacement", stored["llm"]!["model"]!.GetValue<string>());
        Assert.Equal(42, stored["providers"]!["other"]!["futureProvider"]!.GetValue<int>());
        Assert.Equal("synthetic-secret", stored["futureSettings"]!["credential"]!.GetValue<string>());
        Assert.Equal(raw["providers"]!["process-test"]!.ToJsonString(), stored["providers"]!["process-test"]!.ToJsonString());
        var run = await Run("run", "Uses the new default", "--format", "json"); Assert.Equal(0, run.Exit);
        Assert.Equal("replacement", (await provider.NextRequest()).GetProperty("model").GetString()); Assert.Equal(1, provider.Count);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("PROCESS-TEST")]
    [InlineData("disabled")]
    [InlineData("unsupported")]
    [InlineData("bad-limits")]
    public async Task Models_executable_refuses_invalid_selections_without_fallback_or_partial_config_writes(string kind)
    {
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(TextReply("must not call"))); Seed(provider.Url);
        using var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db"));
        var raw = JsonNode.Parse(database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'")!)!.AsObject();
        var id = kind is "missing" or "PROCESS-TEST" ? kind : "process-test";
        if (kind == "disabled") raw["providers"]![id]!["enabled"] = false;
        if (kind == "unsupported") raw["providers"]![id]!["type"] = "unavailable";
        if (kind == "bad-limits") raw["providers"]![id]!["maxOutputTokens"] = 0;
        SaveModelsRaw(database, raw); var before = database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'");
        foreach (var action in new[] { "set", "test" })
        {
            var result = await Run("models", action, "--provider", id, "--model", "must-not-save", "--format", "json");
            Assert.Equal(2, result.Exit); Assert.Equal(before, database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'"));
        }
        Assert.Equal(0, provider.Count);
    }

    [Fact]
    public async Task Models_executable_probe_uses_selected_model_caps_no_tools_and_leaves_database_unchanged()
    {
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(TextReply("synthetic-secret response must stay private"))); Seed(provider.Url);
        using var database = new ConfigDatabase(Path.Combine(Profile, "configcli.db"));
        var raw = JsonNode.Parse(database.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'")!)!.AsObject();
        raw["providers"]!["process-test"]!["maxOutputTokens"] = 16; SaveModelsRaw(database, raw);
        // Compare a fully checkpointed database, not pre-write pages awaiting WAL flush.
        database.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
        var bytes = ReadModelsDatabase();
        var result = await Run("models", "test", "--model", "probe-override", "--max-tokens", "64", "--format", "json");
        Assert.True(result.Exit == 0, result.Output + result.Error + " Requests=" + provider.Count); Assert.Empty(result.Error); Assert.DoesNotContain("synthetic-secret", result.Output);
        Assert.DoesNotContain(provider.Url, result.Output); Assert.Equal("passed", Json(result.Output).GetProperty("data").GetProperty("status").GetString());
        var request = await provider.NextRequest(); Assert.Equal("probe-override", request.GetProperty("model").GetString());
        Assert.True(request.GetProperty("stream").GetBoolean());
        Assert.Equal(16, request.GetProperty("max_tokens").GetInt32());
        Assert.True(!request.TryGetProperty("tools", out var tools) || tools.ValueKind == JsonValueKind.Null || tools.GetArrayLength() == 0);
        Assert.Single(request.GetProperty("messages").EnumerateArray()); Assert.Equal(1, provider.Count);
        Assert.Equal(bytes, ReadModelsDatabase());
        Assert.Equal(0L, database.ExecuteScalar<long>("SELECT COUNT(*) FROM ConversationState"));
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("http-error")]
    [InlineData("too-long")]
    [InlineData("generated-limit")]
    [InlineData("line-limit")]
    [InlineData("empty")]
    [InlineData("timeout")]
    public async Task Models_executable_probe_fails_cleanly_without_tool_execution_retries_or_secret_output(string kind)
    {
        var target = Path.Combine(Workspace, "must-not-write.txt");
        await using var provider = new FakeProvider(async (_, _, token) =>
        {
            if (kind == "timeout") await Task.Delay(Timeout.Infinite, token);
            return kind switch { "tool" => ToolReply("write", new { filePath = target, content = "unsafe" }), "http-error" => "synthetic-secret failure", "too-long" => TextReply(new string('x', 300000)), "generated-limit" => TextReply(new string('x', 5000)), "line-limit" => TextReply(new string('x', 70000)), "empty" => TextReply(""), _ => TextReply("OK") };
        }, _ => kind == "http-error" ? 401 : 200);
        Seed(provider.Url);
        var result = await Run("models", "test", "--timeout", "1", "--format", "json");
        Assert.Equal(kind == "timeout" ? 124 : 1, result.Exit); Assert.Empty(result.Error);
        Assert.DoesNotContain("synthetic-secret", result.Output); Assert.DoesNotContain(provider.Url, result.Output);
        Assert.False(File.Exists(target)); Assert.Equal(1, provider.Count);
        Assert.Equal(0, (await Run("config", "show", "--format", "json")).Exit);
    }

    [Fact]
    public async Task Models_executable_reports_profile_ownership_in_the_requested_format_without_network_calls()
    {
        await using var provider = new FakeProvider((_, _, _) => Task.FromResult(TextReply("must not call"))); Seed(provider.Url);
        using var lease = Automaton.Cli.Services.CliProfileSession.Acquire(Profile);
        foreach (var action in new[] { "list", "test", "set" })
        {
            var result = await Run("models", action, "--provider", "process-test", "--format", "json");
            Assert.Equal(75, result.Exit); Assert.Empty(result.Error);
            Assert.Equal("models " + action, Json(result.Output).GetProperty("command").GetString());
            Assert.Equal(75, Json(result.Output).GetProperty("exitCode").GetInt32());
        }
        Assert.Equal(0, provider.Count);
    }

    private static void SaveModelsRaw(ConfigDatabase database, JsonObject raw) => database.Execute("UPDATE Config SET Value=@json WHERE Key='app_config'", new SqliteParameter("@json", raw.ToJsonString()));
    private byte[] ReadModelsDatabase()
    {
        using var input = new FileStream(Path.Combine(Profile, "configcli.db"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream(); input.CopyTo(bytes); return bytes.ToArray();
    }
}
