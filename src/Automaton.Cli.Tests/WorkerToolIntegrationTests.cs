using System.Reflection;
using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Streaming;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Terminal.Gui;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class WorkerToolIntegrationTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell = new();
    private readonly string _state = "cli-worker-tool-" + Guid.NewGuid().ToString("N");
    private readonly List<CliWorkerSnapshot> _started = [];
    public WorkerToolIntegrationTests()
    { Tui.Init(new FakeDriver()); _shell.InitializeUi(); SynchronizationContext.SetSynchronizationContext(_previous); }
    public void Dispose()
    {
        foreach (var worker in _started)
        {
            new ConversationPersistenceService(worker.StateId).DeleteStateAndArchives();
            ConfigDatabase.Instance.Execute("DELETE FROM CliWorkerReports WHERE Id=@id", new SqliteParameter("@id", worker.Id));
        }
        _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous);
    }
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    private static void Set(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static AppConfig Config(bool cloud = true) => new()
    {
        DefaultProvider = "captured", Llm = new() { Provider = "captured", Model = "selected-model", ContextLimitTokens = 32768 },
        Providers = new() { ["captured"] = new() { Type = "mock", IsCloud = cloud, DefaultModel = "selected-model", MaxOutputTokens = 128 } }
    };
    private ToolContext Bind(CliApplication app)
    {
        Set(app, "_persistenceService", new CliConversationPersistence(_state));
        return new() { ConversationStateId = _state, SessionId = Guid.NewGuid().ToString(), Directory = Environment.CurrentDirectory, Worktree = Environment.CurrentDirectory,
            Messages = [new() { Role = "system", Content = "Original instructions\n\n[Compressed conversation summary]\nPrivate older user history" },
                new() { Role = "user", Content = "Private current parent history" }] };
    }
    private ITool Registered(CliApplication app) => Field<ServiceProvider>(app, "_serviceProvider").GetServices<ITool>().Single(tool => tool.Id == "background_worker");
    private async Task<CliWorkerSnapshot> Start(CliApplication app, ITool tool, ToolContext context)
    {
        var result = await tool.ExecuteAsync("{\"action\":\"start\",\"title\":\"Concept\",\"brief\":\"Explain a concept\"}", context.WithCancellation(default));
        var id = (string)result.Metadata["workerId"];
        var worker = Field<CliWorkers>(app, "_workers").ForOwner(new(_state)).Single(item => item.Id == id); _started.Add(worker); return worker;
    }

    [Fact]
    public async Task Registered_tool_starts_an_independent_worker_and_queues_a_report_for_this_parent()
    {
        await using var app = new CliApplication(Config()); var context = Bind(app); var registry = new CliToolRegistry();
        var provider = new Provider(); app.ConfigureWorkers(_shell.Chat, context, registry, new Factory(provider));
        app.ConfigureWorkerPage(_shell);
        var tool = Registered(app); await registry.RegisterAsync(tool);
        CliWorkerSnapshot worker;
        await using (var foreground = new CliExecutionBudget(CliExecutionLimits.Interactive, default))
        {
            using var scope = ExecutionBudgetScope.Enter(foreground);
            worker = await Start(app, await registry.GetToolAsync(tool.Id) ?? throw new Exception("Missing tool"), context);
        }
        var workers = Field<CliWorkers>(app, "_workers"); await workers.WaitAsync(new(_state), worker.Id);
        Assert.Equal(CliWorkerStatus.Succeeded, Assert.Single(workers.ForOwner(new(_state))).Status);
        Assert.Equal(1, provider.Calls); Assert.Equal("selected-model", provider.Model);
        UiActionTestDriver.ChooseShell("Workers");
        var list = _shell.Workers.Root.Subviews.OfType<ListView>().Single();
        for (var i = 0; i < 600 && list.Source?.ToList().Cast<Automaton.Cli.Pages.PageListItem>().Any(item => item.Key?.EndsWith(worker.Id) == true) != true; i++)
        { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); Thread.Sleep(5); }
        Assert.Contains(list.Source.ToList().Cast<Automaton.Cli.Pages.PageListItem>(), item => item.Key?.EndsWith(worker.Id) == true);
        var report = app.PeekWorkerReport(context); Assert.NotNull(report); Assert.Equal(worker.Id, report.Id);
        var saved = await new CliConversationPersistence(worker.StateId).LoadStateAsync();
        Assert.Contains("Original instructions", saved!.Messages[0].Content); Assert.DoesNotContain(saved.Messages, message => message.Content.Contains("Private"));
        var listed = await tool.ExecuteAsync("{\"action\":\"list\"}", context);
        Assert.Contains(worker.Id, listed.Output); Assert.Contains("Succeeded", listed.Output);
        var retry = await tool.ExecuteAsync(JsonSerializer.Serialize(new { action = "retry_report", worker_id = worker.Id }), context);
        Assert.Contains("not re-run", retry.Output); Assert.Equal(1, provider.Calls);
        await tool.ExecuteAsync("{\"action\":\"clear\"}", context); Assert.Empty(workers.ForOwner(new(_state)));
        Assert.NotNull(app.PeekWorkerReport(context)); Assert.NotNull(await new CliConversationPersistence(worker.StateId).LoadStateAsync());
    }

    [Theory]
    [InlineData("state")]
    [InlineData("project")]
    [InlineData("history")]
    [InlineData("session")]
    public async Task Other_contexts_cannot_launch_or_list_this_parents_workers(string changed)
    {
        await using var app = new CliApplication(Config()); var context = Bind(app);
        app.ConfigureWorkers(_shell.Chat, context, new ToolRegistry(), new Factory(new()));
        var other = context.WithCancellation(default);
        if (changed == "state") other.ConversationStateId = "other";
        if (changed == "project") other.ProjectId = "other";
        if (changed == "history") other.Messages = [.. context.Messages];
        if (changed == "session") other.SessionId = "other";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Registered(app).ExecuteAsync("{\"action\":\"list\"}", other));
        Assert.Empty(Field<CliWorkers>(app, "_workers").ForOwner(new(_state)));
    }

    [Fact]
    public async Task Local_model_and_nested_worker_start_are_rejected()
    {
        await using var app = new CliApplication(Config(false)); var context = Bind(app);
        app.ConfigureWorkers(_shell.Chat, context, new ToolRegistry(), new Factory(new()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Start(app, Registered(app), context));
        context.ConversationStateId = "workers/" + Guid.NewGuid().ToString("N");
        Assert.Throws<InvalidOperationException>(() => app.CaptureWorkerParent(context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Saved_cloud_option_controls_registered_worker_admission(bool cloud)
    {
        var config = Config(false); var form = new ProviderSettingsDialog(config, "offline-test.db", false);
        var view = form.BuildView(); Tui.Top.Add(view); Tui.Top.LayoutSubviews();
        var tabs = Find(view).OfType<TabView>().Single(); tabs.SelectedTab = tabs.Tabs.Single(tab => tab.Text.ToString() == "Model options");
        Tui.Top.LayoutSubviews(); var check = Field<CheckBox>(form.Editor, "_providerIsCloud");
        Assert.False(check.Checked); if (cloud) { check.SetFocus(); check.ProcessKey(new(Key.Enter, new())); }
        var save = Find(view).OfType<Button>().Single(button => button.Text.ToString() == "Save"); save.SetFocus(); save.ProcessKey(new(Key.Enter, new()));
        var edited = form.Result!.Value.UpdatedConfig!;
        CliConfigurationEdit.Apply(config, edited); Tui.Top.Remove(view); view.Dispose();
        var provider = new Provider(); await using var app = new CliApplication(config); var context = Bind(app);
        app.ConfigureWorkers(_shell.Chat, context, new ToolRegistry(), new Factory(provider));
        if (!cloud)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Start(app, Registered(app), context));
            Assert.Empty(Field<CliWorkers>(app, "_workers").ForOwner(new(_state))); Assert.Equal(0, provider.Calls);
        }
        else
        {
            var worker = await Start(app, Registered(app), context);
            await Field<CliWorkers>(app, "_workers").WaitAsync(worker.Owner, worker.Id).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, provider.Calls); Assert.Equal(CliWorkerStatus.Succeeded, Assert.Single(Field<CliWorkers>(app, "_workers").ForOwner(worker.Owner)).Status);
        }
    }

    private static IEnumerable<View> Find(View view) => view.Subviews.SelectMany(child => new[] { child }.Concat(Find(child)));

    [Fact]
    public void Hosted_schema_filter_withholds_worker_tool_without_mutating_other_schemas()
    {
        var read = new JsonSchema(); var worker = new JsonSchema(); var schemas = new Dictionary<string, JsonSchema> { ["read"] = read, ["background_worker"] = worker };
        var filtered = CliApplication.WithoutHostedWorkerSchema(new(), schemas);
        Assert.Same(read, Assert.Single(filtered).Value); Assert.Equal(2, schemas.Count);
    }

    [Fact]
    public async Task Hosted_service_registration_accepts_the_cli_worker_schema_filter_without_model_calls()
    {
        var config = Config(); config.Providers["captured"].Type = "openai-compatible";
        config.Providers["captured"].ApiKey = "offline-fixture"; config.Providers["captured"].BaseUrl = "https://offline.invalid";
        await using var app = new CliApplication(config);
        var hosted = Field<ServiceProvider>(app, "_serviceProvider").GetService<IRemoteConversationService>();
        Assert.IsType<CliBudgetedConversationService>(hosted);
    }

    [Fact]
    public async Task Stopped_report_cannot_start_replacement_workers_until_a_human_turn()
    {
        await using var app = new CliApplication(Config()); var context = Bind(app);
        app.ConfigureWorkers(_shell.Chat, context, new ToolRegistry(), new Factory(new()));
        Set(app, "_workerStartBlockedForStoppedReport", true);
        Assert.Throws<InvalidOperationException>(() => app.CaptureWorkerParent(context));
        Assert.Equal(_state, app.WorkerOwner(context).StateId);
        Set(app, "_workerStartBlockedForStoppedReport", false);
        Assert.Equal(_state, app.CaptureWorkerParent(context).Owner.StateId);
    }

    [Fact]
    public async Task Live_worker_chat_cannot_be_opened_as_an_editable_foreground_parent()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new Provider { Wait = entered };
        await using var app = new CliApplication(Config()); var context = Bind(app);
        app.ConfigureWorkers(_shell.Chat, context, new ToolRegistry(), new Factory(provider));
        var worker = await Start(app, Registered(app), context); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.SwitchToSavedChatAsync(_shell.Chat, context, worker.StateId));
        var workers = Field<CliWorkers>(app, "_workers"); workers.Stop(new(_state), worker.Id);
        await workers.WaitAsync(new(_state), worker.Id).WaitAsync(TimeSpan.FromSeconds(3));
    }

    private sealed class Factory(Provider provider) : IProviderFactory
    { public IAIProvider CreateProvider(string providerId, ProviderConfig config) => provider; }
    private sealed class Provider : IAIProvider
    {
        internal int Calls; internal string? Model; internal TaskCompletionSource? Wait;
        public string Id => "fixture";
        public async Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        { Calls++; Model = model; if (Wait != null) { Wait.SetResult(); await Task.Delay(Timeout.Infinite, cancellationToken); } return new() { Text = "Concept report" }; }
    }
}
