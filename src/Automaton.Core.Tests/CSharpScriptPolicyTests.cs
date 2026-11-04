using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Tools.Models;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Core.Tests;

[CollectionDefinition("CSharpScriptPolicy", DisableParallelization = true)]
public sealed class CSharpScriptPolicyCollection { }

[Collection("CSharpScriptPolicy")]
public sealed class CSharpScriptPolicyTests
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Automaton.Core.Tests.CSharp", Guid.NewGuid().ToString("N"))).FullName;
    private ToolContext Context() => new() { Directory = _folder, SessionId = "policy-session" };
    private sealed class EmptyServices : IServiceProvider { public object? GetService(Type type) => null; }
    private static JsonElement Payload(ToolResult value) => JsonSerializer.Deserialize<JsonElement>(value.Output);
    private static string Args(string script) => JsonSerializer.Serialize(new { script, timeoutMs = 10000 });

    [Fact]
    public async Task Existing_constructor_and_default_result_contract_still_work()
    {
        Assert.NotNull(typeof(CSharpScriptTool).GetConstructor([typeof(IServiceProvider)]));
        var tool = new CSharpScriptTool(new EmptyServices()); var before = Environment.CurrentDirectory;
        var result = await tool.ExecuteAsync(Args("Console.Write(\"default output\"); return 42;"), Context());
        var payload = Payload(result); Assert.True(payload.GetProperty("success").GetBoolean());
        Assert.Equal("42", payload.GetProperty("returnValue").GetString()); Assert.Equal("default output", payload.GetProperty("stdout").GetString());
        Assert.Equal(before, Environment.CurrentDirectory);
    }
    [Fact]
    public async Task Managed_reference_policy_keeps_typed_script_globals_available()
    {
        var tool = new CSharpScriptTool(new EmptyServices(), new() { ManagedReferencesOnly = true, AllowRuntimeFallback = false });
        var result = await tool.ExecuteAsync(Args("return Context.SessionId;"), Context());
        Assert.True(Payload(result).GetProperty("success").GetBoolean(), result.Output);
        Assert.Equal("policy-session", Payload(result).GetProperty("returnValue").GetString()); Assert.Equal("roslyn-script", result.Metadata["strategy"]);
    }
    [Fact]
    public async Task Opt_in_runtime_failure_never_repeats_side_effects()
    {
        var tool = new CSharpScriptTool(new EmptyServices(), new() { ManagedReferencesOnly = true, AllowRuntimeFallback = false });
        var result = await tool.ExecuteAsync(Args("File.AppendAllText(\"counter\", \"once\"); throw new InvalidOperationException(\"one failure\");"), Context());
        Assert.False(Payload(result).GetProperty("success").GetBoolean()); Assert.Equal("once", await File.ReadAllTextAsync(Path.Combine(_folder, "counter")));
    }
    [Theory]
    [InlineData("new string('x', 100000)")]
    [InlineData("new { text = new string('x', 100000) }")]
    public async Task Opt_in_return_limit_is_explicit_and_does_not_replay_the_script(string expression)
    {
        var writers = new List<StringWriter>();
        var tool = new CSharpScriptTool(new EmptyServices(), new()
        {
            ManagedReferencesOnly = true, AllowRuntimeFallback = false, MaximumFormattedValueCharacters = 64,
            OutputWriterFactory = () => { var writer = new StringWriter(); writers.Add(writer); return writer; }
        });
        var result = await tool.ExecuteAsync(Args("File.AppendAllText(\"counter\", \"once\"); Console.Write(\"bounded value test\"); return " + expression + ";"), Context());
        Assert.False(Payload(result).GetProperty("success").GetBoolean()); Assert.Contains("output limit", Payload(result).GetProperty("error").GetString());
        Assert.Equal("once", await File.ReadAllTextAsync(Path.Combine(_folder, "counter"))); Assert.Equal(2, writers.Count);
    }
    [Fact]
    public void Nested_prompt_callbacks_are_not_serialized_into_context_snapshots()
    {
        var context = Context();
        context.AskPermissionWithCancellationCallback = (_, _) => Task.CompletedTask;
        context.AskQuestionWithCancellationCallback = (_, _) => Task.FromResult(QuestionResponse.Unanswered());
        var snapshot = JsonSerializer.Serialize(context);
        Assert.DoesNotContain("askPermission", snapshot, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("askQuestion", snapshot, StringComparison.OrdinalIgnoreCase);
    }
}
