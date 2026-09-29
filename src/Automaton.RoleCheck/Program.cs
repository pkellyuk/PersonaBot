// Exercises RoleExecutionService, the shared implementation behind both role paths:
// the conversation host (RemoteConversationService, which is what normal chats use)
// and the in-process Auto/Dream loop in MainWindowViewModel.
//
// Roles were silently dead for a long time because nothing asserted that a configured
// role actually gets invoked, so the checks below cover both halves of the decision:
// which roles are eligible, and what the eligible ones are shown.

using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Streaming;

var failures = new List<string>();

// A real repository so the git snapshot has something to report. The check only reads.
var repositoryDirectory = FindRepositoryRoot(AppContext.BaseDirectory);
if (repositoryDirectory == null)
{
    Console.WriteLine("FAIL: could not locate the Automaton git repository from the test binary location.");
    return 1;
}

var conversation = new List<Message>
{
    new() { Id = "1", Role = "system", Content = "You are Automaton." },
    new() { Id = "2", Role = "user", Content = "Add a null check." },
    new() { Id = "3", Role = "assistant", Content = "Done, added the guard clause." }
};

// ── an after_each_turn role runs, and is shown the right material ──────────────
var criticProvider = new RecordingProvider();
var criticConfig = ConfigWith(new AgentConfig
{
    Name = "Code Critic",
    SystemPrompt = "Critique the change.",
    InvokeWhen = AgentInvocationMode.AfterEachTurn
});

var criticResponses = await RoleExecutionService.RunRolesAsync(
    criticConfig, criticProvider, "test-model", 4096, conversation,
    repositoryDirectory, null, "Add a null check.", false, null, CancellationToken.None);

if (criticResponses.Count != 1)
{
    failures.Add($"invocation: an after_each_turn role produced {criticResponses.Count} responses, expected 1");
}
else if (criticResponses[0].RoleName != "Code Critic")
{
    failures.Add($"invocation: response carried role name '{criticResponses[0].RoleName}', expected 'Code Critic'");
}

if (criticProvider.Calls.Count != 1)
{
    failures.Add($"invocation: provider was called {criticProvider.Calls.Count} times, expected 1");
}
else
{
    var systemPrompt = criticProvider.Calls[0][0].Content;
    var rolePrompt = criticProvider.Calls[0][1].Content;

    if (systemPrompt != "Critique the change.")
    {
        failures.Add("prompt: the role's configured system prompt was not sent as the system message");
    }

    if (!rolePrompt.Contains("Done, added the guard clause."))
    {
        failures.Add("prompt: the role was not shown the latest assistant reply");
    }

    if (!rolePrompt.Contains("Add a null check."))
    {
        failures.Add("prompt: the role was not shown the latest user message");
    }

    if (!rolePrompt.Contains("Git repository:"))
    {
        failures.Add("prompt: the role was not shown the git working tree");
    }
}

// ── the invokeWhen string persisted by the settings UI still matches at runtime ─
// The settings UI compares case-insensitively while the old runtime check used an
// exact switch, so this asserts the stored form is the form the runtime honours.
var storedContext = await RoleExecutionService.BuildContextAsync(
    conversation, repositoryDirectory, "Add a null check.", CancellationToken.None);

var storedRole = new AgentConfig
{
    Name = "Code Critic",
    SystemPrompt = "Critique the change.",
    InvokeWhen = "after_each_turn"
};

if (!RoleExecutionService.ShouldRunRoleForContext(storedRole, storedContext))
{
    failures.Add("config: the 'after_each_turn' value written to config.db is not honoured at runtime");
}

// ── roles that must stay silent ───────────────────────────────────────────────
await ExpectNoRun("manual roles", new AgentConfig
{
    Name = "Manual",
    SystemPrompt = "Only when asked.",
    InvokeWhen = AgentInvocationMode.Manual
}, repositoryDirectory);

await ExpectNoRun("disabled roles", new AgentConfig
{
    Name = "Off",
    SystemPrompt = "Should not run.",
    InvokeWhen = AgentInvocationMode.AfterEachTurn,
    Disable = true
}, repositoryDirectory);

await ExpectNoRun("roles with no system prompt", new AgentConfig
{
    Name = "Blank",
    SystemPrompt = "   ",
    InvokeWhen = AgentInvocationMode.AfterEachTurn
}, repositoryDirectory);

// ── when_pending_changes_exist must not fire outside a repository ─────────────
// git reports "not a git repository" on stderr and exits non-zero; treating that
// output as a repository root once made every directory look like a dirty repo.
var nonRepositoryDirectory = Path.Combine(Path.GetTempPath(), "automaton-rolecheck-not-a-repo");
Directory.CreateDirectory(nonRepositoryDirectory);

await ExpectNoRun("when_pending_changes_exist outside a repository", new AgentConfig
{
    Name = "Diff Reviewer",
    SystemPrompt = "Review pending changes.",
    InvokeWhen = AgentInvocationMode.WhenPendingChangesExist
}, nonRepositoryDirectory);

// ── a failing role is reported and does not take the turn down ────────────────
var failingProvider = new RecordingProvider { ThrowThis = new InvalidOperationException("provider exploded") };
var reportedFailures = new List<string>();
var failedResponses = await RoleExecutionService.RunRolesAsync(
    ConfigWith(new AgentConfig
    {
        Name = "Breaks",
        SystemPrompt = "Boom.",
        InvokeWhen = AgentInvocationMode.AfterEachTurn
    }),
    failingProvider, "test-model", 4096, conversation,
    repositoryDirectory, null, "hi", false,
    (roleKey, error) => reportedFailures.Add($"{roleKey}: {error}"),
    CancellationToken.None);

if (failedResponses.Count != 0)
{
    failures.Add("failure handling: a throwing role still produced a response");
}

if (reportedFailures.Count != 1)
{
    failures.Add($"failure handling: {reportedFailures.Count} failures were reported, expected 1");
}

// ── an empty reply is not appended to the conversation ────────────────────────
var silentProvider = new RecordingProvider { ReplyText = "   " };
var silentResponses = await RoleExecutionService.RunRolesAsync(
    criticConfig, silentProvider, "test-model", 4096, conversation,
    repositoryDirectory, null, "hi", false, null, CancellationToken.None);

if (silentResponses.Count != 0)
{
    failures.Add("empty replies: a whitespace-only role reply was kept");
}

// ── a role that thinks until the budget runs out is reported, not skipped ──────
// DeepSeek V4 Flash, 29 Sep 2026: 6,014 characters of reasoning, no text,
// finish_reason=length - and "Use roles" looked switched off because nothing said so.
var thinkingProvider = new RecordingProvider { ReplyText = null, Reasoning = new string('x', 6014), FinishReason = "length" };
var thinkingFailures = new List<string>();
var thinkingResponses = await RoleExecutionService.RunRolesAsync(
    criticConfig, thinkingProvider, "test-model", 32000, conversation,
    repositoryDirectory, null, "hi", false, (role, error) => thinkingFailures.Add($"{role}: {error}"), CancellationToken.None);

if (thinkingResponses.Count != 0 || thinkingFailures.Count != 1 || !thinkingFailures[0].Contains("budget thinking and gave no answer"))
{
    failures.Add($"thinking budget: expected one reported failure, got responses={thinkingResponses.Count}, failures=[{string.Join("; ", thinkingFailures)}]");
}

// ── roles get room to think, unless thinking is off for them ───────────────────
if (thinkingProvider.MaxTokensSeen.LastOrDefault() != 1400 + RoleExecutionService.RoleThinkingAllowanceTokens)
{
    failures.Add($"thinking budget: a thinking role should get {1400 + RoleExecutionService.RoleThinkingAllowanceTokens} tokens, got {thinkingProvider.MaxTokensSeen.LastOrDefault()}");
}

var plainProvider = new RecordingProvider();
await RoleExecutionService.RunRolesAsync(
    criticConfig, plainProvider, "test-model", 32000, conversation,
    repositoryDirectory, null, "hi", false, null, CancellationToken.None, thinkingOff: true);
if (plainProvider.MaxTokensSeen.LastOrDefault() != 1400)
{
    failures.Add($"thinking budget: a role with thinking off should get 1400 tokens, got {plainProvider.MaxTokensSeen.LastOrDefault()}");
}

if (RoleExecutionService.RoleTokenBudget(4096, thinkingOff: false) != 4096)
{
    failures.Add("thinking budget: the chat's own max tokens must still cap the role");
}

// ── NO_ACTION is a pass, however the model dresses it ─────────────────────────
foreach (var pass in new[] { "NO_ACTION", "no_action", "`NO_ACTION`", "**NO_ACTION**", "NO_ACTION.", "\"NO_ACTION\"", " [NO_ACTION] ", "no action" })
{
    if (!RoleExecutionService.IsNoAction(pass))
    {
        failures.Add($"no action: '{pass}' should count as a pass");
    }
}

foreach (var feedback in new[] { "NO_ACTION needed, but rename x", "Proceed with T17 now.", "No action is needed on the tests, but finish T17." })
{
    if (RoleExecutionService.IsNoAction(feedback))
    {
        failures.Add($"no action: '{feedback}' is feedback, not a pass");
    }
}

var passingProvider = new RecordingProvider { ReplyText = "NO_ACTION." };
var passing = await RoleExecutionService.RunRolesAsync(
    criticConfig, passingProvider, "test-model", 4096, conversation,
    repositoryDirectory, null, "hi", false, null, CancellationToken.None);
if (passing.Count != 0)
{
    failures.Add("no action: a NO_ACTION reply was kept as feedback");
}

if (!passingProvider.Calls[0][1].Content.Contains($"reply with exactly {RoleExecutionService.NoActionReply}"))
{
    failures.Add("no action: the role prompt does not say how to pass");
}

// ── rounds: keep going while a role speaks, stop when they all pass ──────────
var scripted = new Queue<List<RoleResponse>>(new[]
{
    new List<RoleResponse> { new("Proceed", "Proceed", "Do T17 now.") },
    new List<RoleResponse> { new("Proceed", "Proceed", "Now do T18.") },
    new List<RoleResponse>()
});
var acted = new List<int>();
var rounds = await RoleExecutionService.RunRoundsAsync(
    _ => Task.FromResult(scripted.Dequeue()),
    (_, round) => { acted.Add(round); return Task.FromResult(true); },
    null,
    CancellationToken.None);
if (rounds != 2 || acted.Count != 2 || scripted.Count != 0)
{
    failures.Add($"rounds: expected 2 rounds of feedback then a pass, got rounds={rounds}, acted={acted.Count}, left={scripted.Count}");
}

// ── rounds: the same feedback twice means the assistant is not moving ─────────
var stuckReasons = new List<string>();
var stuckActs = 0;
var stuck = await RoleExecutionService.RunRoundsAsync(
    _ => Task.FromResult(new List<RoleResponse> { new("Proceed", "Proceed", "Do  T17 now.") }),
    (_, _) => { stuckActs++; return Task.FromResult(true); },
    stuckReasons.Add,
    CancellationToken.None);
if (stuck != 1 || stuckActs != 1 || stuckReasons.Count != 1 || !stuckReasons[0].Contains("same feedback twice"))
{
    failures.Add($"rounds: repeated feedback should stop after one act, got rounds={stuck}, acts={stuckActs}, reasons=[{string.Join("; ", stuckReasons)}]");
}

// ── rounds: a turn that could not run ends them ───────────────────────────────
var failedTurnRounds = await RoleExecutionService.RunRoundsAsync(
    round => Task.FromResult(new List<RoleResponse> { new("Proceed", "Proceed", $"Step {round}") }),
    (_, _) => Task.FromResult(false),
    null,
    CancellationToken.None);
if (failedTurnRounds != 1)
{
    failures.Add($"rounds: a failed turn should end the rounds after one, got {failedTurnRounds}");
}

// ── rounds: Stop ends them ────────────────────────────────────────────────────
using (var stop = new CancellationTokenSource())
{
    var stoppedRounds = await RoleExecutionService.RunRoundsAsync(
        round => Task.FromResult(new List<RoleResponse> { new("Proceed", "Proceed", $"Step {round}") }),
        (_, round) => { if (round == 3) { stop.Cancel(); } return Task.FromResult(true); },
        null,
        stop.Token);
    if (stoppedRounds != 3)
    {
        failures.Add($"rounds: Stop should end the rounds at 3, got {stoppedRounds}");
    }
}

// ── missing provider or model degrades quietly rather than throwing ───────────
var withoutProvider = await RoleExecutionService.RunRolesAsync(
    criticConfig, null, "test-model", 4096, conversation,
    repositoryDirectory, null, "hi", false, null, CancellationToken.None);

if (withoutProvider.Count != 0)
{
    failures.Add("guards: roles ran without an AI provider");
}

var withoutModel = await RoleExecutionService.RunRolesAsync(
    criticConfig, new RecordingProvider(), string.Empty, 4096, conversation,
    repositoryDirectory, null, "hi", false, null, CancellationToken.None);

if (withoutModel.Count != 0)
{
    failures.Add("guards: roles ran without a resolved model");
}

// ── the transcript wire format the UI parses back into a labelled bubble ──────
var formatted = RoleExecutionService.FormatRoleContent("Code Critic", "Rename it.");
if (formatted != "[Role: Code Critic]\nRename it.")
{
    failures.Add($"format: role content was '{formatted}', expected '[Role: Code Critic]\\nRename it.'");
}

if (failures.Count == 0)
{
    Console.WriteLine("PASS: role invocation, gating, prompt content, and failure handling checks passed.");
    return 0;
}

foreach (var failure in failures)
{
    Console.WriteLine($"FAIL: {failure}");
}
return 1;

AppConfig ConfigWith(params AgentConfig[] agents)
{
    var config = new AppConfig();
    for (var index = 0; index < agents.Length; index++)
    {
        config.Agents[agents[index].Name ?? $"role-{index}"] = agents[index];
    }

    return config;
}

async Task ExpectNoRun(string description, AgentConfig role, string workingDirectory)
{
    var provider = new RecordingProvider();
    var responses = await RoleExecutionService.RunRolesAsync(
        ConfigWith(role), provider, "test-model", 4096, conversation,
        workingDirectory, null, "hi", false, null, CancellationToken.None);

    if (responses.Count != 0 || provider.Calls.Count != 0)
    {
        failures.Add($"gating: {description} should not run, but the provider was called {provider.Calls.Count} time(s)");
    }
}

static string? FindRepositoryRoot(string startDirectory)
{
    var directory = new DirectoryInfo(startDirectory);
    while (directory != null)
    {
        if (Directory.Exists(Path.Combine(directory.FullName, ".git")))
        {
            return directory.FullName;
        }

        directory = directory.Parent;
    }

    return null;
}

/// <summary>
/// Records the messages it was asked to complete and answers with a canned reply, so
/// the checks can assert on what a role was actually shown without calling a model.
/// </summary>
internal sealed class RecordingProvider : IAIProvider
{
    public string Id => "recording";

    public List<List<Message>> Calls { get; } = new();

    public string? ReplyText { get; set; } = "Looks right, but rename the variable.";

    public Exception? ThrowThis { get; set; }

    public string? Reasoning { get; set; }

    public string FinishReason { get; set; } = "stop";

    public List<int?> MaxTokensSeen { get; } = new();

    public Task<AIResponse> GenerateResponseAsync(
        List<Message> messages,
        Dictionary<string, JsonSchema> tools,
        string model,
        double? temperature = null,
        int? maxTokens = null,
        CancellationToken cancellationToken = default,
        Action<string>? textDeltaCallback = null,
        RawStreamRecorder? rawStreamRecorder = null)
    {
        Calls.Add(messages);
        MaxTokensSeen.Add(maxTokens);

        if (ThrowThis != null)
        {
            throw ThrowThis;
        }

        return Task.FromResult(new AIResponse { Text = ReplyText, Reasoning = Reasoning, FinishReason = FinishReason });
    }
}
